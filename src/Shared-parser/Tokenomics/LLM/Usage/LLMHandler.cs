using System.Collections.Immutable;
using System.Globalization;
using SharedParser.Tokenomics.LLM.Models;

namespace SharedParser.Tokenomics.LLM.Usage;

public static class LLMHandler
{
    public readonly record struct UsageResult(
        UsageProvider Provider,
        long PromptTokens,
        long CachedTokens,
        long CompletionTokens,
        long TotalTokens,
        long ReasoningTokens,
        long CacheCreationTokens);

    public static LLMStats PopulateUsage( UsageProvider provider, IEnumerable<KeyValuePair<string, string>> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var fieldSnapshot = fields as IReadOnlyList<KeyValuePair<string, string>> ?? fields.ToArray();

        if (!TryGetUsage(provider, fieldSnapshot, out var usage, out _))
        {
            return new LLMStats();
        }

        return CreateStats(usage, fieldSnapshot);
    }

    public static LLMStats PopulateUsage(string model, IEnumerable<KeyValuePair<string, string>> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var fieldSnapshot = fields as IReadOnlyList<KeyValuePair<string, string>> ?? fields.ToArray();
        if (!TryGetUsage(model, fieldSnapshot, out var usage))
        {
            return new LLMStats();
        }

        return CreateStats(usage, fieldSnapshot);
    }

    private static LLMStats CreateStats(
        UsageResult usage,
        IReadOnlyList<KeyValuePair<string, string>> fields)
    {
        return new LLMStats
        {
            Provider = usage.Provider,
            UsageAvailable = true,
            InputTokens = ToInt32(usage.PromptTokens),
            OutputTokens = ToInt32(usage.CompletionTokens),
            CachedTokens = ToInt32(usage.CachedTokens),
            TotalTokens = ToInt32(usage.TotalTokens),
            ReasoningTokens = ToInt32(usage.ReasoningTokens),
            CacheCreationTokens = ToInt32(usage.CacheCreationTokens),
            IsJailbreakDetected = ReadBoolean(
                fields,
                "Usage.Is_Jailbreak_Detected"),
            IsContentFiltered = ReadBoolean(
                fields,
                "Usage.Is_Content_Filtered")
        };
    }

    private static bool ReadBoolean(
        IReadOnlyList<KeyValuePair<string, string>> fields,
        string path)
    {
        foreach (var field in fields)
        {
            if (MatchesPath(field.Key, path) &&
                bool.TryParse(field.Value, out var value))
            {
                return value;
            }
        }

        return false;
    }

    private static int ToInt32(long value)
    {
        return value switch
        {
            < 0 => 0,
            > int.MaxValue => int.MaxValue,
            _ => (int)value
        };
    }
    public static bool TryGetUsage(
        string model,
        IEnumerable<KeyValuePair<string, string>> fields,
        out UsageResult usage)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var fieldSnapshot = fields as IReadOnlyList<KeyValuePair<string, string>>
            ?? fields.ToArray();

        var detectedProvider = ModelMap.GetUsageProvider(model);

        if (detectedProvider != UsageProvider.Unknown)
        {
            if (TryGetUsage(
                detectedProvider,
                fieldSnapshot,
                out usage,
                out var invalid))
            {
                return true;
            }

            if (invalid)
            {
                return false;
            }
        }

        foreach (var provider in Enum.GetValues<UsageProvider>())
        {
            if (provider == UsageProvider.Unknown ||
                provider == detectedProvider)
            {
                continue;
            }

            if (TryGetUsage(provider, fieldSnapshot, out usage, out var invalid))
            {
                return true;
            }

            if (invalid)
            {
                return false;
            }
        }

        usage = default;
        return false;
    }

    private static bool TryGetUsage(
        UsageProvider provider,
        IReadOnlyList<KeyValuePair<string, string>> fields,
        out UsageResult usage,
        out bool invalid)
    {
        usage = default;
        invalid = false;

        if (fields.Any(field =>
            field.Key.Equals("Usage.ParseError", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(field.Value) ||
            field.Key.Equals("Usage.Available", StringComparison.OrdinalIgnoreCase) &&
                bool.TryParse(field.Value, out var available) && !available))
        {
            invalid = true;
            return false;
        }

        if (!ModelMap.TryGetUsageFields(provider, out var fieldMap))
        {
            return false;
        }

        var paths = fieldMap.PromptTokens.Concat(fieldMap.CompletionTokens).Concat(fieldMap.CachedTokens)
            .Concat(fieldMap.TotalTokens).Concat(fieldMap.ReasoningTokens).Concat(fieldMap.CacheCreationTokens);
        if (fields.Any(field => paths.Any(path => MatchesPath(field.Key, path)) &&
            (!long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
                value < 0 || value > int.MaxValue)))
        {
            // A different provider must not reinterpret invalid mapped counters as valid usage.
            invalid = true;
            return false;
        }

        var promptFound = TryReadMaximum( fields, fieldMap.PromptTokens, out var promptTokens);
        var cachedFound = TryReadMaximum( fields, fieldMap.CachedTokens, out var cachedTokens);
        var completionFound = TryReadMaximum( fields, fieldMap.CompletionTokens, out var completionTokens);
        var totalFound = TryReadMaximum( fields, fieldMap.TotalTokens, out var totalTokens);
        var reasoningFound = TryReadMaximum( fields, fieldMap.ReasoningTokens,out var reasoningTokens);
        var cacheCreationFound = TryReadMaximum( fields, fieldMap.CacheCreationTokens, out var cacheCreationTokens);

        if (!promptFound || !completionFound)
        {
            return false;
        }

        if (fieldMap.AddCacheTokensToPrompt)
        {
            promptTokens += cachedTokens + cacheCreationTokens;
        }

        if (fieldMap.AddReasoningTokensToCompletion)
        {
            completionTokens += reasoningTokens;
        }

        if (!totalFound)
        {
            totalTokens = promptTokens + completionTokens;
        }

        if (cachedTokens > promptTokens || promptTokens > int.MaxValue || completionTokens > int.MaxValue ||
            totalTokens > int.MaxValue)
        {
            invalid = true;
            return false;
        }

        usage = new UsageResult( provider, promptTokens, cachedTokens, completionTokens, totalTokens,
            reasoningTokens, cacheCreationTokens);

        return true;
    }

    private static bool TryReadMaximum(
        IReadOnlyList<KeyValuePair<string, string>> fields,
        ImmutableArray<string> paths,
        out long value)
    {
        value = 0;
        var found = false;

        foreach (var path in paths)
        {
            foreach (var field in fields)
            {
                if (!MatchesPath(field.Key, path) ||
                    !long.TryParse(
                        field.Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedValue) || parsedValue < 0 || parsedValue > int.MaxValue)
                {
                    continue;
                }

                value = found
                    ? Math.Max(value, parsedValue)
                    : parsedValue;

                found = true;
            }
        }

        return found;
    }

    private static bool MatchesPath(string fieldName, string path)
    {
        if (fieldName.Equals(
            path,
            StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return fieldName.Length > path.Length &&
            fieldName.EndsWith(
                path,
                StringComparison.OrdinalIgnoreCase) &&
            fieldName[fieldName.Length - path.Length - 1] == '.';
    }

    private static string Format(long value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }
}