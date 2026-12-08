using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using LiteDB;
using MagicPromptExtension.WebAPI;
using SwarmUI.Core;
using SwarmUI.Utils;
using JsonPropertyAttribute = Newtonsoft.Json.JsonPropertyAttribute;
using NullValueHandling = Newtonsoft.Json.NullValueHandling;

namespace MagicPromptExtension;

internal static class ModelStats
{
    private const int RecentSkipLimit = 100;
    private static readonly object DatabaseLock = new();

    internal sealed record Attempt(
        string Path,
        string Key,
        string Provider,
        string Model,
        long Revision
    );

    internal sealed record Row(
        [property: JsonProperty("provider")] string Provider,
        [property: JsonProperty("model")] string Model,
        [property: JsonProperty("completed")] long Completed,
        [property: JsonProperty("errors")] long Errors,
        [property: JsonProperty("latency_ms", NullValueHandling = NullValueHandling.Include)]
            double? LatencyMs,
        [property: JsonProperty("skip_completed")] long SkipCompleted,
        [property: JsonProperty("skipped")] long Skipped,
        [property: JsonProperty("response_cost_count")] long ResponseCostCount,
        [property: JsonProperty(
            "response_cost_total",
            NullValueHandling = NullValueHandling.Include
        )]
            decimal? ResponseCostTotal,
        [property: JsonProperty("skipped_cost_count")] long SkippedCostCount,
        [property: JsonProperty(
            "skipped_cost_total",
            NullValueHandling = NullValueHandling.Include
        )]
            decimal? SkippedCostTotal,
        [property: JsonProperty("recent_skip_completed")] int RecentSkipCompleted,
        [property: JsonProperty("recent_skipped")] int RecentSkipped
    );

    internal sealed record Usage(BsonDocument Record, decimal? Cost);

    internal sealed class Receipt(Attempt attempt, Usage usage)
    {
        internal readonly Attempt Attempt = attempt;
        internal readonly Usage Usage = usage;
        internal int Used;
    }

    private static string DatabasePath =>
        Path.GetFullPath(Path.Combine(Program.DataDir, "MagicPrompt", "Stats.db"));

    // The provider IDs contain no NUL. A fixed-size digest avoids index size and collation limits.
    private static string Key(string provider, string model) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{provider}\0{model}")));

    private static LiteDatabase Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        return new LiteDatabase(new ConnectionString { Filename = path });
    }

    internal static Attempt BeginAttempt(string provider, string model)
    {
        try
        {
            string path = DatabasePath;
            string key = Key(provider, model);
            lock (DatabaseLock)
            {
                using LiteDatabase database = Open(path);
                BsonDocument row = database.GetCollection("models").FindById(key);
                return new Attempt(path, key, provider, model, row?["revision"].AsInt64 ?? 0);
            }
        }
        catch (Exception ex)
        {
            Logs.Warning($"MagicPrompt: could not read the model stats revision: {ex.Message}");
            return null;
        }
    }

    internal static void CompleteAttempt(
        Attempt attempt,
        double? latencyMs,
        ChatResult fetched,
        string responseJson
    )
    {
        if (attempt == null)
        {
            return;
        }

        Usage usage = CaptureUsage(attempt, responseJson, latencyMs.HasValue);
        bool committed = Update(
            attempt,
            (row, records) =>
            {
                if (latencyMs is double latency)
                {
                    row["completed"] = row["completed"].AsInt64 + 1;
                    row["latency_total_ms"] = row["latency_total_ms"].AsDouble + latency;
                    if (usage?.Cost is decimal cost)
                    {
                        row["response_cost_count"] = Count(row, "response_cost_count") + 1;
                        AddCost(row, "response_cost_total", cost);
                    }
                }
                else
                {
                    row["errors"] = row["errors"].AsInt64 + 1;
                }
                if (usage != null)
                {
                    records.EnsureIndex("model_key");
                    records.Insert(usage.Record);
                }
            }
        );
        if (committed && latencyMs.HasValue && fetched != null)
        {
            fetched.StatsReceipt = new Receipt(attempt, usage);
        }
    }

    // Store the original usage JSON so optional fields and numeric precision survive unchanged.
    // Usage parsing is independent of the prompt parser, including for billed but unusable replies.
    private static Usage CaptureUsage(Attempt attempt, string responseJson, bool completed)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return null;
        }

        try
        {
            using JsonDocument response = JsonDocument.Parse(responseJson);
            JsonElement root = response.RootElement;
            JsonElement usage = ResponseField(root, "usage");
            if (usage.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            decimal? cost = ReportedCost(attempt.Provider, usage);
            BsonDocument record = new()
            {
                ["_id"] = Guid.NewGuid().ToString("N"),
                ["model_key"] = attempt.Key,
                ["provider"] = attempt.Provider,
                ["model"] = attempt.Model,
                ["revision"] = attempt.Revision,
                ["received_at_utc"] = DateTime.UtcNow,
                ["status"] = completed ? "completed" : "error",
                ["skipped"] = BsonValue.Null,
                ["usage_json"] = usage.GetRawText(),
            };
            foreach (
                (string source, string target) in new[]
                {
                    ("id", "provider_request_id"),
                    ("model", "reported_model"),
                }
            )
            {
                record[target] = BsonValue.Null;
                try
                {
                    JsonElement field = ResponseField(root, source);
                    if (field.ValueKind == JsonValueKind.String)
                    {
                        record[target] = new BsonValue(field.GetString());
                    }
                }
                catch (InvalidOperationException)
                {
                    // System.Text.Json rejects incomplete UTF-16 that the prompt parser accepts.
                    // Keep the usable response and usage when optional identity is malformed.
                }
            }
            return new Usage(record, cost);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement ResponseField(JsonElement source, string name)
    {
        JsonElement result = default;
        if (source.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (JsonProperty property in source.EnumerateObject())
        {
            try
            {
                // Preserve last-property-wins behavior without decoding unrelated malformed names.
                if (property.NameEquals(name))
                {
                    result = property.Value;
                }
            }
            catch (InvalidOperationException)
            {
                // An invalid optional property name must not hide usable fields or fail generation.
            }
        }
        return result;
    }

    private static decimal? ReportedCost(string provider, JsonElement usage)
    {
        if (provider != "openrouter")
        {
            return null;
        }

        JsonElement amount = ResponseField(usage, "cost");
        if (
            amount.ValueKind != JsonValueKind.Number
            || !amount.TryGetDecimal(out decimal value)
            || value < 0
        )
        {
            return null;
        }
        // A tiny nonzero charge outside decimal's range is unknown, never free.
        string significand = amount.GetRawText().Split('e', 'E')[0];
        return value != 0 || !significand.Any(c => c >= '1' && c <= '9') ? value : null;
    }

    private static decimal? StoredCost(BsonDocument record)
    {
        if (!record["usage_json"].IsString)
        {
            return null;
        }

        try
        {
            using JsonDocument usage = JsonDocument.Parse(record["usage_json"].AsString);
            return ReportedCost(record["provider"].AsString, usage.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void RebuildDollarCohorts(
        BsonDocument row,
        ILiteCollection<BsonDocument> records
    )
    {
        row["response_cost_count"] = row["skipped_cost_count"] = 0L;
        row["response_cost_total"] = row["skipped_cost_total"] = 0m;
        foreach (BsonDocument record in records.Find(Query.EQ("model_key", row["_id"])))
        {
            if (
                record["revision"].AsInt64 != row["revision"].AsInt64
                || record["status"].AsString != "completed"
                || StoredCost(record) is not decimal cost
            )
            {
                continue;
            }

            string prefix =
                record["skipped"].IsBoolean && record["skipped"].AsBoolean ? "skipped" : "response";
            row[$"{prefix}_cost_count"] = Count(row, $"{prefix}_cost_count") + 1;
            AddCost(row, $"{prefix}_cost_total", cost);
        }
    }

    private static bool EnsureDollarCohorts(BsonDocument row, ILiteCollection<BsonDocument> records)
    {
        if (
            row.ContainsKey("response_cost_count")
            && row.ContainsKey("response_cost_total")
            && row.ContainsKey("skipped_cost_count")
            && row.ContainsKey("skipped_cost_total")
        )
        {
            return false;
        }

        RebuildDollarCohorts(row, records);
        return true;
    }

    private static long Count(BsonDocument row, string field) =>
        row[field].IsNull ? 0 : row[field].AsInt64;

    private static decimal Cost(BsonDocument row, string field) =>
        row[field].IsNull ? 0m : row[field].AsDecimal;

    private static decimal? ReadCost(BsonDocument row, string field) =>
        row.ContainsKey(field) && row[field].IsNull ? null : Cost(row, field);

    private static void AddCost(BsonDocument row, string field, decimal cost)
    {
        // Missing fields are legacy zeros; an explicit null is an unrepresentable total.
        if (row.ContainsKey(field) && row[field].IsNull)
        {
            return;
        }

        try
        {
            decimal previous = Cost(row, field);
            decimal total = previous + cost;
            // Decimal can silently discard small charges at large magnitudes without overflowing.
            // Preserve raw evidence and mark the total unavailable until its groups can be rebuilt.
            row[field] =
                total - previous == cost && total - cost == previous
                    ? new BsonValue(total)
                    : BsonValue.Null;
        }
        catch (OverflowException)
        {
            // Keep the request, raw usage and outcome even if the displayed estimate is unavailable.
            row[field] = BsonValue.Null;
        }
    }

    internal static void RecordSkipIf(ChatResult fetched, bool skipped)
    {
        // The in-memory receipt is issued only after committing this response's successful attempt.
        Receipt receipt = fetched.StatsReceipt;
        if (receipt == null || Interlocked.Exchange(ref receipt.Used, 1) != 0)
        {
            return;
        }

        Update(
            receipt.Attempt,
            (row, records) =>
            {
                row["skip_completed"] = row["skip_completed"].AsInt64 + 1;
                if (skipped)
                {
                    row["skipped"] = row["skipped"].AsInt64 + 1;
                }

                BsonArray recent = row["recent_skip_outcomes"] as BsonArray ?? new BsonArray();
                recent.Add(skipped);
                if (recent.Count > RecentSkipLimit)
                {
                    recent.RemoveAt(0);
                }

                row["recent_skip_outcomes"] = recent;
                if (receipt.Usage != null)
                {
                    receipt.Usage.Record["skipped"] = skipped;
                    records.Update(receipt.Usage.Record);
                }
                if (skipped && receipt.Usage?.Cost is decimal skippedCost)
                {
                    if (row["response_cost_total"].IsNull)
                    {
                        // Each cohort may fit after separating a response from the combined total.
                        RebuildDollarCohorts(row, records);
                    }
                    else
                    {
                        row["response_cost_count"] = Count(row, "response_cost_count") - 1;
                        AddCost(row, "response_cost_total", -skippedCost);
                        row["skipped_cost_count"] = Count(row, "skipped_cost_count") + 1;
                        AddCost(row, "skipped_cost_total", skippedCost);
                    }
                }
            },
            requireCompletion: true
        );
    }

    private static bool Update(
        Attempt attempt,
        Action<BsonDocument, ILiteCollection<BsonDocument>> increment,
        bool requireCompletion = false
    )
    {
        try
        {
            lock (DatabaseLock)
            {
                using LiteDatabase database = Open(attempt.Path);
                database.BeginTrans();
                ILiteCollection<BsonDocument> models = database.GetCollection("models");
                BsonDocument row =
                    models.FindById(attempt.Key)
                    ?? NewRow(attempt.Key, attempt.Provider, attempt.Model, 0);
                if (
                    row["revision"].AsInt64 != attempt.Revision
                    || (requireCompletion && row["completed"].AsInt64 == 0)
                )
                {
                    database.Rollback();
                    return false;
                }
                ILiteCollection<BsonDocument> records = database.GetCollection("usage");
                EnsureDollarCohorts(row, records);
                increment(row, records);
                models.Upsert(row);
                Commit(database);
                return true;
            }
        }
        catch (Exception ex)
        {
            Logs.Warning($"MagicPrompt: could not update model stats: {ex.Message}");
            return false;
        }
    }

    private static BsonDocument NewRow(string key, string provider, string model, long revision) =>
        new()
        {
            ["_id"] = key,
            ["provider"] = provider,
            ["model"] = model,
            ["revision"] = revision,
            ["completed"] = 0L,
            ["errors"] = 0L,
            ["latency_total_ms"] = 0d,
            ["skip_completed"] = 0L,
            ["skipped"] = 0L,
            ["recent_skip_outcomes"] = new BsonArray(),
            ["response_cost_count"] = 0L,
            ["response_cost_total"] = 0m,
            ["skipped_cost_count"] = 0L,
            ["skipped_cost_total"] = 0m,
        };

    internal static Row[] Read()
    {
        lock (DatabaseLock)
        {
            using LiteDatabase database = Open(DatabasePath);
            database.BeginTrans();
            Row[] stats = Read(database);
            Commit(database);
            return stats;
        }
    }

    internal static Row[] Reset(string provider, string model)
    {
        lock (DatabaseLock)
        {
            using LiteDatabase database = Open(DatabasePath);
            database.BeginTrans();
            ILiteCollection<BsonDocument> models = database.GetCollection("models");
            string key = Key(provider, model);
            long revision = models.FindById(key)?["revision"].AsInt64 ?? 0;
            models.Upsert(NewRow(key, provider, model, checked(revision + 1)));
            database.GetCollection("usage").DeleteMany(Query.EQ("model_key", key));
            Row[] stats = Read(database);
            Commit(database);
            return stats;
        }
    }

    private static void Commit(LiteDatabase database)
    {
        if (!database.Commit())
        {
            throw new InvalidOperationException("The model stats transaction did not commit.");
        }
    }

    private static Row[] Read(LiteDatabase database)
    {
        ILiteCollection<BsonDocument> models = database.GetCollection("models");
        ILiteCollection<BsonDocument> records = database.GetCollection("usage");
        return models
            .FindAll()
            .ToArray()
            .Select(row =>
            {
                if (EnsureDollarCohorts(row, records))
                {
                    models.Update(row);
                }

                long completed = row["completed"].AsInt64;
                BsonArray recent = row["recent_skip_outcomes"] as BsonArray;
                return new Row(
                    Provider: row["provider"].AsString,
                    Model: row["model"].AsString,
                    Completed: completed,
                    Errors: row["errors"].AsInt64,
                    LatencyMs: completed == 0 ? null : row["latency_total_ms"].AsDouble / completed,
                    SkipCompleted: row["skip_completed"].AsInt64,
                    Skipped: row["skipped"].AsInt64,
                    ResponseCostCount: Count(row, "response_cost_count"),
                    ResponseCostTotal: ReadCost(row, "response_cost_total"),
                    SkippedCostCount: Count(row, "skipped_cost_count"),
                    SkippedCostTotal: ReadCost(row, "skipped_cost_total"),
                    RecentSkipCompleted: recent?.Count ?? 0,
                    RecentSkipped: recent?.Count(outcome => outcome.AsBoolean) ?? 0
                );
            })
            .ToArray();
    }
}
