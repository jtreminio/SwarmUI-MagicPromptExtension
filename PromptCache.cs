using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

public class PromptCache
{
    private readonly Dictionary<CacheKey, Response> _cache = new();
    private readonly LinkedList<CacheKey> _accessOrder = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheKey>> _cacheNodes = new();
    private readonly Dictionary<CacheKey, TaskCompletionSource<PendingResult>> _pendingRequests =
        new();
    private readonly Dictionary<CacheKey, int> _attemptCounts = new();
    private readonly Dictionary<CacheKey, int> _activeCallers = new();
    private readonly object _lock = new();
    private long _generation;

    private readonly int _maxSize;
    private const int DefaultTimeoutMs = 90_000;

    /// <summary>Maximum number of LLM calls made for one cache key while callers are actively contending for it.
    /// The count resets once every caller for that key has finished, so a later batch starts fresh.</summary>
    private const int MaxAttempts = 2;

    /// <summary>Outcome handed from the thread that owned an attempt to the threads waiting on it.
    /// A null <see cref="Value"/> means the attempt failed and <see cref="Error"/> explains why.</summary>
    private sealed record PendingResult(Response Value, string Error);

    /// <summary>A response and its completed decision records are published as one cache entry.</summary>
    internal sealed class Response
    {
        internal string Text { get; }
        private readonly JArray _decisions;
        internal bool Cacheable =>
            _decisions.All(record => (string)record["status"] is not ("error" or "cancelled"));

        internal Response(string text, IEnumerable<JObject> decisions = null)
        {
            Text = text;
            _decisions = new JArray((decisions ?? []).Select(record => record.DeepClone()));
        }

        internal JObject[] DecisionsForTag(int tagIndex) =>
            _decisions
                .OfType<JObject>()
                .Select(record =>
                {
                    JObject copy = (JObject)record.DeepClone();
                    copy["tag_index"] = tagIndex;
                    return copy;
                })
                .ToArray();
    }

    /// <summary>A null seed represents normal cache mode, which reuses responses across image seeds.</summary>
    private readonly record struct CacheKey(
        string Prompt,
        string Instructions,
        string ModelId,
        string Backend,
        string Thinking,
        long? Seed,
        string DecisionIdentity
    )
    {
        internal long Generation { get; init; }
    }

    public PromptCache(int maxSize = 1000)
    {
        _maxSize = maxSize;
    }

    /// <summary>
    /// Gets a cached result or creates a new one using the provided function.
    /// Handles request deduplication - if another thread is already fetching the same key,
    /// this thread will wait for that result instead of making a duplicate request.
    /// If the in-flight request fails, the waiting threads do not all fail with it: one of them
    /// takes over and retries (still only one request in flight at a time), up to <see cref="MaxAttempts"/>
    /// calls total for the key. Returns null once the attempts are exhausted, with <paramref name="error"/>
    /// describing the last failure.
    /// </summary>
    public string GetOrCreate(
        string prompt,
        string instructionId,
        string modelId,
        string thinking,
        Func<string> createValue,
        int timeoutMs,
        out string error
    )
    {
        return GetOrCreate(
            prompt,
            instructionId,
            modelId,
            thinking,
            string.Empty,
            0,
            true,
            createValue,
            timeoutMs,
            CancellationToken.None,
            out error
        );
    }

    public string GetOrCreate(
        string prompt,
        string instructionId,
        string modelId,
        string thinking,
        Func<string> createValue,
        int timeoutMs,
        CancellationToken cancellationToken,
        out string error
    )
    {
        return GetOrCreate(
            prompt,
            instructionId,
            modelId,
            thinking,
            string.Empty,
            0,
            true,
            createValue,
            timeoutMs,
            cancellationToken,
            out error
        );
    }

    /// <summary>
    /// Gets a cached result using either normal matching (any image seed) or strict matching (same image seed),
    /// or creates and caches a new result.
    /// </summary>
    public string GetOrCreate(
        string prompt,
        string instructionId,
        string modelId,
        string thinking,
        string backend,
        long seed,
        bool useCache,
        Func<string> createValue,
        int timeoutMs,
        CancellationToken cancellationToken,
        out string error
    )
    {
        return GetOrCreateResponse(
            prompt,
            instructionId,
            modelId,
            thinking,
            backend,
            seed,
            useCache,
            () => new Response(createValue()),
            timeoutMs,
            cancellationToken,
            out error
        )?.Text;
    }

    internal Response GetOrCreateResponse(
        string prompt,
        string instructionId,
        string modelId,
        string thinking,
        string backend,
        long seed,
        bool useCache,
        Func<Response> createValue,
        int timeoutMs,
        CancellationToken cancellationToken,
        out string error,
        string decisionIdentity = null
    )
    {
        var cacheKey = BuildCacheKey(
            prompt,
            instructionId,
            modelId,
            backend,
            thinking,
            useCache ? null : seed
        );
        var effectiveTimeout = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;
        error = null;

        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            cacheKey = cacheKey with
            {
                DecisionIdentity = decisionIdentity,
                Generation = _generation,
            };
            if (TryGetFromCacheLocked(cacheKey, out var cachedResult))
            {
                return cachedResult;
            }

            _activeCallers[cacheKey] = _activeCallers.GetValueOrDefault(cacheKey) + 1;
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TaskCompletionSource<PendingResult> pendingTcs = null;

                lock (_lock)
                {
                    if (TryGetFromCacheLocked(cacheKey, out var cachedResult))
                    {
                        return cachedResult;
                    }

                    if (_pendingRequests.TryGetValue(cacheKey, out var existingTcs))
                    {
                        Logs.Debug(
                            "MagicPromptExtension.PromptCache: another thread is already fetching this prompt, waiting..."
                        );
                        pendingTcs = existingTcs;
                    }
                    else if (_attemptCounts.GetValueOrDefault(cacheKey) >= MaxAttempts)
                    {
                        Logs.Debug(
                            $"MagicPromptExtension.PromptCache: giving up, {MaxAttempts} attempts already failed for this prompt"
                        );
                        error ??= $"LLM request failed {MaxAttempts} times";
                        return null;
                    }
                    else
                    {
                        // We are the owner of this attempt - create a TaskCompletionSource for other threads to wait on
                        _attemptCounts[cacheKey] = _attemptCounts.GetValueOrDefault(cacheKey) + 1;
                        _pendingRequests[cacheKey] = new TaskCompletionSource<PendingResult>();
                    }
                }

                // If another thread was already fetching, wait for it OUTSIDE the lock
                if (pendingTcs != null)
                {
                    var waited = WaitForPendingRequest(
                        pendingTcs,
                        effectiveTimeout,
                        cancellationToken,
                        out bool retryable,
                        out string waitError
                    );
                    if (waited != null)
                    {
                        return waited;
                    }

                    error = waitError ?? error;
                    if (!retryable)
                    {
                        return null;
                    }

                    // The owner failed - loop back to either retry ourselves or wait on whoever got there first
                    continue;
                }

                // Make the request OUTSIDE the lock to avoid blocking other threads
                Response result = null;
                string attemptError = null;
                try
                {
                    result = createValue();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(result?.Text))
                    {
                        result = null;
                        attemptError = "LLM returned an empty response";
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    lock (_lock)
                    {
                        int attempts = _attemptCounts.GetValueOrDefault(cacheKey) - 1;
                        if (attempts > 0)
                        {
                            _attemptCounts[cacheKey] = attempts;
                        }
                        else
                        {
                            _attemptCounts.Remove(cacheKey);
                        }

                        SignalPendingRequestLocked(
                            cacheKey,
                            null,
                            "The in-flight LLM request was cancelled"
                        );
                        CleanupPendingRequestLocked(cacheKey);
                    }

                    throw;
                }
                catch (Exception ex)
                {
                    attemptError = ex.Message;
                    Logs.Error($"MagicPromptExtension.PromptCache: factory failed: {ex.Message}");
                }

                lock (_lock)
                {
                    if (result != null)
                    {
                        if (result.Cacheable && cacheKey.Generation == _generation)
                        {
                            AddToCacheLocked(cacheKey, result);
                        }

                        _attemptCounts.Remove(cacheKey);
                    }

                    SignalPendingRequestLocked(cacheKey, result, attemptError);
                    CleanupPendingRequestLocked(cacheKey);
                }

                if (result != null)
                {
                    return result;
                }

                // Our attempt failed - loop back, another attempt may still be available
                error = attemptError;
            }
        }
        finally
        {
            lock (_lock)
            {
                int remaining = _activeCallers.GetValueOrDefault(cacheKey) - 1;
                if (remaining > 0)
                {
                    _activeCallers[cacheKey] = remaining;
                }
                else
                {
                    // Last caller for this key is done - forget the failed attempts so a later batch starts fresh
                    _activeCallers.Remove(cacheKey);
                    _attemptCounts.Remove(cacheKey);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            // Let existing callers finish together while new callers use a fresh cache identity.
            _generation++;
            _cache.Clear();
            _accessOrder.Clear();
            _cacheNodes.Clear();
        }
    }

    private static CacheKey BuildCacheKey(
        string prompt,
        string instructions,
        string modelId,
        string backend,
        string thinking,
        long? seed
    )
    {
        return new CacheKey(
            NormalizePrompt(prompt),
            instructions ?? string.Empty,
            modelId?.ToLowerInvariant() ?? string.Empty,
            backend ?? string.Empty,
            string.IsNullOrWhiteSpace(thinking)
            || thinking.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : thinking.ToLowerInvariant(),
            seed,
            null
        );
    }

    private static string NormalizePrompt(string prompt)
    {
        return string.IsNullOrWhiteSpace(prompt)
            ? string.Empty
            : new string(
                prompt.Trim().ToLowerInvariant().Where(c => !char.IsWhiteSpace(c)).ToArray()
            );
    }

    private bool TryGetFromCacheLocked(CacheKey key, out Response cachedResult)
    {
        if (!_cache.TryGetValue(key, out cachedResult))
        {
            return false;
        }

        Logs.Debug(
            key.Seed.HasValue
                ? "MagicPromptExtension.PromptCache: strict cache hit (prompt, seed, and model matched)"
                : "MagicPromptExtension.PromptCache: cache hit"
        );
        if (_cacheNodes.TryGetValue(key, out var node))
        {
            _accessOrder.Remove(node);
            _accessOrder.AddLast(node);
        }
        return true;
    }

    private void AddToCacheLocked(CacheKey key, Response value)
    {
        while (_cache.Count >= _maxSize)
        {
            var oldestNode = _accessOrder.First;
            if (oldestNode != null)
            {
                var oldestKey = oldestNode.Value;
                _cache.Remove(oldestKey);
                _cacheNodes.Remove(oldestKey);
                _accessOrder.RemoveFirst();
            }
            else
            {
                break;
            }
        }

        _cache[key] = value;

        if (_cacheNodes.TryGetValue(key, out var existingNode))
        {
            _accessOrder.Remove(existingNode);
        }

        var newNode = _accessOrder.AddLast(key);
        _cacheNodes[key] = newNode;
    }

    private void SignalPendingRequestLocked(CacheKey key, Response result, string error)
    {
        if (_pendingRequests.TryGetValue(key, out var tcs))
        {
            tcs.TrySetResult(new PendingResult(result, error));
        }
    }

    private void CleanupPendingRequestLocked(CacheKey key)
    {
        _pendingRequests.Remove(key);
    }

    /// <summary>Waits on an in-flight attempt owned by another thread. Returns the value on success, or null on
    /// failure with <paramref name="retryable"/> set when it is worth looping back for another attempt.</summary>
    private static Response WaitForPendingRequest(
        TaskCompletionSource<PendingResult> tcs,
        int timeoutMs,
        CancellationToken cancellationToken,
        out bool retryable,
        out string error
    )
    {
        retryable = false;
        error = null;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            if (!tcs.Task.Wait(timeoutMs, cancellationToken))
            {
                Logs.Warning(
                    $"MagicPromptExtension.PromptCache: timeout after {timeoutMs}ms waiting for pending request"
                );
                error = $"Timed out after {timeoutMs}ms waiting on an in-flight LLM request";
                return null;
            }

            stopwatch.Stop();
            var result = tcs.Task.Result;

            if (result?.Value == null)
            {
                Logs.Debug(
                    "MagicPromptExtension.PromptCache: waited for owner request, but it failed - retrying if attempts remain"
                );
                error = result?.Error;
                retryable = true;
                return null;
            }

            Logs.Debug(
                $"MagicPromptExtension.PromptCache: waited {stopwatch.ElapsedMilliseconds}ms for owner request"
            );
            return result.Value;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logs.Debug("MagicPromptExtension.PromptCache: cache wait cancelled by Swarm interrupt");
            throw;
        }
        catch (Exception ex)
        {
            Logs.Error(
                $"MagicPromptExtension.PromptCache: error waiting for pending request: {ex.Message}"
            );
            error = ex.Message;
            return null;
        }
    }
}
