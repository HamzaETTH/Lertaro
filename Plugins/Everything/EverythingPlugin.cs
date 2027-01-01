using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lertaro.Core;
using Lertaro.PluginSdk.Abstractions;
using Lertaro.PluginSdk.Abstractions.Plugins;
using Lertaro.PluginSdk.Services;

namespace Lertaro.Plugins.Everything;

public sealed class EverythingPlugin : IPlugin, IInstantResultProvider, IFullSearchFileResultProvider, IConfigurable, ITranslationProvider
{
    public string Name => TranslationService.Get("Everything_PluginName");
    public string Description => TranslationService.Get("Everything_PluginDesc");
    public IReadOnlyList<string> SupportedCultures => TranslationService.GetSupportedCultures(typeof(EverythingPlugin).Assembly);
    public IReadOnlyDictionary<string, string> GetTranslations(string cultureName) =>
        TranslationService.LoadEmbeddedTranslations(typeof(EverythingPlugin).Assembly, cultureName, "Plugin");

    // Inline searches have directory semantics the full-index provider cannot infer.
    public bool SupportsInlineSearch => false;

    internal const int QuickLimit = 12;
    internal const int FullLimit = 2000;
    public PluginConfigSchema GetConfigSchema() => Configuration.Create();

    public IEnumerable<InstantResultItem> GetInstantResults(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || !SearchOptions.Enabled || IsCustomCommand(query))
            return [];

        var term = SearchQueryService.StripQueryTokens(query).Trim();
        if (term.Length == 0)
            return [];

        var settings = UserSettings.Load();
        var options = SearchOptions.Read(settings);
        foreach (var (type, trigger) in settings.ResultTypeTriggers)
        {
            if (trigger.Length != 1 || term[0] != trigger[0]) continue;
            var kind = type switch
            {
                "__builtin::Files" => "File",
                "__builtin::Folders" => "Directory",
                _ => null
            };
            if (kind == null || (options.Kind != "Both" && options.Kind != kind)) return [];
            options = options with { Kind = kind };
            term = term[1..].TrimStart();
            break;
        }
        return Search(term, options.QuickLimit, options, quick: true);
    }

    public IReadOnlyList<InstantResultItem> GetFileResults(string query, int limit) =>
        GetFileResultsStreamed(query, limit).ToArray();

    public IEnumerable<InstantResultItem> GetFileResultsStreamed(string query, int limit)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(query) || !SearchOptions.Enabled || IsCustomCommand(query)) return [];
        var options = SearchOptions.Read(UserSettings.Load());
        return Search(query.Trim(), Math.Min(limit, options.FullLimit), options, quick: false);
    }

    internal static IEnumerable<InstantResultItem> Search(string term, int limit, SearchOptions options, bool quick)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(term) || term.Contains('\0')) return [];
        var plain = term.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or ' ');
        // ponytail: pins and priorities only reorder this bounded window. Page through
        // more SDK results if global ranking is needed for very broad searches.
        var window = quick ? (options.Rules.HasHighPriorityRules ? 1000 : 256) : Math.Clamp(limit * 2, 256, 4000);
        var hits = EverythingSearch.Find(options.Scope(term), window,
            byUsage: quick && plain && options.ByUsage && term.Length >= 3, instance: options.Instance,
            matchPath: plain && options.MatchPath, matchCase: plain && options.MatchCase);
        var rows = Order(hits, term, limit, options, quick, plain);
        if (rows.Count > 0 || !options.Fuzzy || !CanAbbreviate(term))
            return rows;

        // Ask for compact names so broad abbreviations don't fill the window
        // with long generated filenames. Never rewrite an Everything expression.
        var pattern = "*" + string.Join('*', term.ToCharArray()) + "*";
        var fuzzy = EverythingSearch.Find(options.Scope($"len:..{term.Length * 3 + 4} {pattern}"),
            Math.Max(window, 1000), instance: options.Instance, matchCase: options.MatchCase);
        return Order(fuzzy, term, limit, options, quick, plain, fuzzy: true);
    }

    internal static bool CanAbbreviate(string term) =>
        term.Length is >= 3 and <= 32 && term.All(char.IsLetterOrDigit);

    internal static List<InstantResultItem> Order(IEnumerable<InstantResultItem> hits, string term, int limit,
        SearchOptions options, bool quick, bool plain, bool fuzzy = false)
    {
        var allowed = hits.Where(row => options.Allows(row.ActionArgument, row.ResultKind == "Directory"));
        if (limit <= 0) return [];
        if ((!plain && term.Contains("sort:", StringComparison.OrdinalIgnoreCase)) ||
            (!quick && !fuzzy && !options.Prioritize))
            return allowed.Take(limit).ToList();

        // Ordinary Full Search only breaks ties by SDK order. Without High rules,
        // later rows cannot displace a full page of Normal hits. Keep Low as backfill.
        if (!quick && !fuzzy && !options.Rules.HasHighPriorityRules)
        {
            List<InstantResultItem> normal = [], low = [];
            foreach (var row in allowed)
            {
                if (options.Rules.GetPriorityVerdict(row.ActionArgument, row.ResultKind == "Directory").Effect == IndexRuleEffect.Low)
                {
                    if (low.Count < limit) low.Add(row);
                    continue;
                }
                normal.Add(row);
                if (normal.Count == limit) return normal;
            }
            normal.AddRange(low.Take(limit - normal.Count));
            return normal;
        }

        // Apply exclusions before limiting. Explicit pins lead. A precise Quick
        // Search name beats incidental matches. Preserve SDK order within ties.
        return allowed.OrderBy(row =>
        {
            var directory = row.ResultKind == "Directory";
            var verdict = options.Prioritize
                ? options.Rules.GetPriorityVerdict(row.ActionArgument, directory)
                : new ExclusionRuleSet.PriorityVerdict(IndexRuleEffect.Normal, false);
            var grade = plain && quick ? Rank(row, term) : 0;
            var type = quick && directory != options.FoldersFirst ? 1 : 0;
            // An exact app launched often (e.g. Windows Notepad) should still
            // beat an unrelated copy in a higher-ranked folder. Respect High.
            var priority = grade <= 1 && quick && plain && options.ByUsage && verdict.Effect == IndexRuleEffect.Low
                ? (int)IndexRuleEffect.Normal : (int)verdict.Effect;
            return (!verdict.AlwaysTop, grade > 1, -priority, grade,
                fuzzy ? row.Title.Length : 0, type);
        }).Take(limit).ToList();
    }

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static int Rank(InstantResultItem row, string term)
    {
        var name = row.Title;
        if (name.Equals(term, StringComparison.OrdinalIgnoreCase))
            return row.Description.Equals(Home, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        if (row.ResultKind == "File" && Path.GetFileNameWithoutExtension(name).Equals(term, StringComparison.OrdinalIgnoreCase)) return 1;
        if (name.StartsWith(term, StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }

    private const string Commands = "Lertaro.Plugins.CustomCommands";
    private sealed class Command
    {
        public string Keyword { get; init; } = "";
        public bool Enabled { get; init; } = true;
    }

    // Only the host's immutable, boxed JSON is safe to reuse. Replacing the
    // setting changes the key and lets the old snapshot be collected.
    private readonly ConditionalWeakTable<object, Command[]> _parsed = new();

    private bool IsCustomCommand(string query)
    {
        if (!PluginSettingsService.IsComponentEnabled(Commands + ".dll", "InstantProvider", "CustomCommandsInstantProvider"))
            return false;

        var raw = PluginSettingsService.GetSetting<object?>(Commands, "Commands", null);
        if (raw == null) return false;
        Command[] commands;
        try
        {
            commands = raw is JsonElement
                ? _parsed.GetValue(raw, static key => ((JsonElement)key).Deserialize<Command[]>() ?? [])
                : JsonSerializer.SerializeToElement(raw).Deserialize<Command[]>() ?? [];
        }
        catch
        {
            // Malformed settings do not reserve keywords.
            return false;
        }

        foreach (var command in commands)
            if (command is { Enabled: true } && TriggerWord.TryMatch(query, command.Keyword, out _))
                return true;
        return false;
    }
}
