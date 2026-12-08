using MagicPromptExtension.WebAPI;
using MagicPromptExtension.WebAPI.Models;
using SwarmUI.Accounts;

namespace MagicPromptExtension;

public static class ModelListProvider
{
    private const string LoadingPlaceholder = "loading///loading";
    private const string DecisionSettingsDefault = "///Settings default";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);
    private static readonly object _cacheLock = new();
    private static IReadOnlyList<ModelData> _cachedPromptModels;
    private static DateTime _cacheTimeUtc;
    private static long _promptCatalogGeneration;
    private static IReadOnlyList<DecisionModel> _cachedDecisionModels;

    /// <summary>Discard the prompt-model catalog after a provider or preference change.</summary>
    public static void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedPromptModels = null;
            _promptCatalogGeneration++;
        }
    }

    public static List<string> GetModelList(Session session)
    {
        var defaultResponse = new List<string> { LoadingPlaceholder };

        try
        {
            IReadOnlyList<ModelData> models = GetCachedPromptModels(session);
            if (models.Count == 0)
            {
                return defaultResponse;
            }

            HashSet<string> blockedIds = LoadBackendModelIdsForActive("blockedModels");
            HashSet<string> favoritedIds = LoadBackendModelIdsForActive("favoritedModels");

            var favorites = new List<string>();
            var others = new List<string>();
            foreach (ModelData model in models)
            {
                string modelId = model.Model;
                if (string.IsNullOrWhiteSpace(modelId))
                {
                    continue;
                }

                if (blockedIds.Contains(modelId))
                {
                    continue;
                }

                string name = model.Name;
                string costOut = model.CostOut;
                string entry = $"{modelId}///{FormatModelLabel(modelId, name, costOut)}";
                if (favoritedIds.Contains(modelId))
                {
                    favorites.Add(entry);
                }
                else
                {
                    others.Add(entry);
                }
            }

            var list = new List<string>(favorites.Count + others.Count);
            list.AddRange(favorites);
            list.AddRange(others);
            return list.Count > 0 ? list : defaultResponse;
        }
        catch
        {
            return defaultResponse;
        }
    }

    private static HashSet<string> LoadBackendModelIdsForActive(string settingsKey)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            SettingsView settings = SessionSettings.ReadMagicPromptSettings().View;
            string backend = settings?.Backend?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(backend))
            {
                ids.UnionWith(settings.GetModelIds(settingsKey, backend));
            }
        }
        catch
        {
            // fall through with whatever ids we collected
        }
        return ids;
    }

    private static string FormatModelLabel(string id, string name, string price) =>
        $"{(string.IsNullOrWhiteSpace(name) ? id : name)} ‧ {(string.IsNullOrWhiteSpace(price) ? "—" : price.Trim())}";

    public static List<string> GetDecisionQuestions(Session session)
    {
        IReadOnlyList<DecisionQuestion> questions =
            SessionSettings.ReadMagicPromptSettings().Decisions?.Questions ?? [];
        List<string> options =
        [
            questions.Any(question => question.Selected)
                ? "///Settings defaults"
                : "///Settings defaults (none selected)",
        ];
        options.AddRange(questions.Select(question => $"{question.Id}///{question.Title}"));
        return options;
    }

    public static List<string> GetDecisionModelList(Session session)
    {
        // Swarm lists parameter values synchronously, including when decision checks are disabled.
        IReadOnlyList<DecisionModel> models;
        lock (_cacheLock)
        {
            models = _cachedDecisionModels;
        }
        if (models == null)
        {
            return [DecisionSettingsDefault];
        }

        DecisionSettings settings = SessionSettings.ReadMagicPromptSettings().Decisions;
        return FormatDecisionModelOptions(settings, models);
    }

    internal static IReadOnlyList<DecisionModel> ExchangeDecisionModels(
        IReadOnlyList<DecisionModel> models
    )
    {
        lock (_cacheLock)
        {
            IReadOnlyList<DecisionModel> previous = _cachedDecisionModels;
            _cachedDecisionModels = models;
            return previous;
        }
    }

    internal static List<string> FormatDecisionModelOptions(
        DecisionSettings settings,
        IReadOnlyList<DecisionModel> models
    )
    {
        List<string> options = [DecisionSettingsDefault];
        HashSet<string> blocked = new(
            settings?.BlockedModels ?? [],
            StringComparer.OrdinalIgnoreCase
        );
        HashSet<string> favorites = new(
            settings?.FavoritedModels ?? [],
            StringComparer.OrdinalIgnoreCase
        );
        var orderedModels = models
            .Where(row => !blocked.Contains(row.Model))
            .OrderByDescending(row => favorites.Contains(row.Model))
            .ThenByDescending(row =>
                long.TryParse(row.Created?.ToString(), out long created) ? created : 0
            );

        foreach (DecisionModel row in orderedModels)
        {
            options.Add($"{row.Model}///{FormatModelLabel(row.Model, (string)row.Name, row.CostIn)}");
        }
        return options;
    }

    public static List<string> GetInstructionList(Session session)
    {
        var defaultResponse = new List<string> { LoadingPlaceholder };

        try
        {
            var titles = new Dictionary<string, string>();
            SettingsView settings = SessionSettings.ReadMagicPromptSettings().View;
            InstructionSettingsView instructions = settings?.Instructions;

            string prompt = instructions?.Prompt;
            if (!string.IsNullOrWhiteSpace(prompt))
            {
                titles["prompt"] = "Default prompt";
            }

            foreach (CustomInstruction instruction in instructions?.CustomInstructions ?? [])
            {
                if (!string.IsNullOrEmpty(instruction.Title))
                {
                    titles[instruction.Id] = instruction.Title;
                }
            }

            if (titles.Count == 0)
            {
                return defaultResponse;
            }

            IEnumerable<string> savedOrder = settings.InstructionOrder;
            return savedOrder
                .Concat(titles.Keys)
                .Distinct()
                .Where(titles.ContainsKey)
                .Select(id => $"{id}///{titles[id]}")
                .ToList();
        }
        catch
        {
            return defaultResponse;
        }
    }

    private static IReadOnlyList<ModelData> GetCachedPromptModels(Session session)
    {
        long generation;
        lock (_cacheLock)
        {
            if (_cachedPromptModels != null && DateTime.UtcNow - _cacheTimeUtc < CacheTtl)
            {
                return _cachedPromptModels;
            }
            generation = _promptCatalogGeneration;
        }

        IReadOnlyList<ModelData> models = LLMAPICalls
            .FetchModelRows(session)
            .GetAwaiter()
            .GetResult();

        lock (_cacheLock)
        {
            if (generation != _promptCatalogGeneration)
            {
                return _cachedPromptModels ?? [];
            }
            _cachedPromptModels = models;
            _cacheTimeUtc = DateTime.UtcNow;
        }

        return models;
    }
}
