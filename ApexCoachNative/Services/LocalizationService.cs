using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ApexCoach.Services;

public sealed class ArchetypeLocalizedPack
{
    [JsonPropertyName("rune_note")] public string RuneNote { get; set; } = "";
    [JsonPropertyName("laning_plan")] public string LaningPlan { get; set; } = "";
    [JsonPropertyName("mid_late_plan")] public string MidLatePlan { get; set; } = "";
    [JsonPropertyName("powerspikes")] public string Powerspikes { get; set; } = "";
    [JsonPropertyName("why_meta")] public string WhyMeta { get; set; } = "";
}

public sealed class I18nRoot
{
    [JsonPropertyName("supported_languages")] public Dictionary<string, string> SupportedLanguages { get; set; } = new();
    [JsonPropertyName("ui")] public Dictionary<string, Dictionary<string, string>> Ui { get; set; } = new();
    [JsonPropertyName("coach")] public Dictionary<string, Dictionary<string, string>> Coach { get; set; } = new();
    [JsonPropertyName("archetypes")] public Dictionary<string, Dictionary<string, ArchetypeLocalizedPack>> Archetypes { get; set; } = new();
}

public sealed class LocalizationService
{
    private static readonly Regex PlaceholderRegex = new(@"\{([a-zA-Z0-9_]+)(?::([^}]+))?\}", RegexOptions.Compiled);
    private I18nRoot _root = new();

    public IReadOnlyDictionary<string, string> SupportedLanguages => _root.SupportedLanguages;

    public void Load(string assetsDir)
    {
        var path = Path.Combine(assetsDir, "i18n.json");
        var json = File.ReadAllText(path);
        _root = JsonSerializer.Deserialize<I18nRoot>(json) ?? new I18nRoot();
    }

    public string Tr(string lang, string key, params (string Key, object? Value)[] args)
    {
        var table = _root.Ui.TryGetValue(lang, out var t) ? t : (_root.Ui.TryGetValue("en_US", out var en) ? en : null);
        string? tpl = null;
        if (table != null) table.TryGetValue(key, out tpl);
        if (tpl == null && _root.Ui.TryGetValue("en_US", out var enTbl)) enTbl.TryGetValue(key, out tpl);
        tpl ??= key;
        return FormatTemplate(tpl, args);
    }

    public string TrCoach(string lang, string key, params (string Key, object? Value)[] args)
    {
        var table = _root.Coach.TryGetValue(lang, out var t) ? t : (_root.Coach.TryGetValue("en_US", out var en) ? en : null);
        string? tpl = null;
        if (table != null) table.TryGetValue(key, out tpl);
        if (tpl == null && _root.Coach.TryGetValue("en_US", out var enTbl)) enTbl.TryGetValue(key, out tpl);
        tpl ??= key;
        return FormatTemplate(tpl, args);
    }

    public ArchetypeLocalizedPack? GetArchetypePack(string lang, string archetype)
    {
        if (!_root.Archetypes.TryGetValue(lang, out var pack)) return null;
        if (pack.TryGetValue(archetype, out var entry)) return entry;
        return pack.TryGetValue("bruiser_fighter", out var fallback) ? fallback : null;
    }

    private static string FormatTemplate(string template, (string Key, object? Value)[] args)
    {
        if (args.Length == 0 || !template.Contains('{')) return template;
        var map = new Dictionary<string, object?>(args.Length, StringComparer.Ordinal);
        foreach (var (k, v) in args) map[k] = v;

        return PlaceholderRegex.Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (!map.TryGetValue(key, out var val) || val is null) return m.Value;
            var fmt = m.Groups[2].Success ? m.Groups[2].Value : "";
            return FormatValue(val, fmt);
        });
    }

    private static string FormatValue(object val, string fmt)
    {
        if (string.IsNullOrEmpty(fmt)) return Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        try
        {
            if (fmt == "02d") return Convert.ToInt32(val, CultureInfo.InvariantCulture).ToString("D2", CultureInfo.InvariantCulture);
            if (fmt == "+d")
            {
                int n = Convert.ToInt32(val, CultureInfo.InvariantCulture);
                return n >= 0 ? $"+{n}" : n.ToString(CultureInfo.InvariantCulture);
            }
            if (fmt.EndsWith("f", StringComparison.Ordinal) && fmt.StartsWith(".", StringComparison.Ordinal))
            {
                if (int.TryParse(fmt.AsSpan(1, fmt.Length - 2), out int dec))
                {
                    return Convert.ToDouble(val, CultureInfo.InvariantCulture).ToString($"F{dec}", CultureInfo.InvariantCulture);
                }
            }
        }
        catch { }
        return Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
    }
}
