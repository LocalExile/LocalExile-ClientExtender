using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalExile.Client.AssetPipeline.Animation;

/// <summary>Edits the stance tree in .act and its associated view and Melee declarations in NoWind.ao.</summary>
public static partial class PoeActPatcher
{
    private sealed record Stance(string Name, int Start, string? Parent)
    {
        public int InsertAt { get; set; } = -1;
        public Dictionary<string, List<string>> Bindings { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> BindingPositions { get; } = new(StringComparer.Ordinal);
    }

    [GeneratedRegex("""//[^\r\n]*|"(?:[^"\\]|\\.)*"|[\w.-]+|[{}=;]""")]
    private static partial Regex Tokens();

    internal static string ReadAo(ReadOnlySpan<byte> act)
    {
        if (act.Length % 2 != 0) throw new InvalidDataException("Invalid UTF-16LE ACT.");
        string text = Encoding.Unicode.GetString(act);
        var tokens = Tokens().Matches(text).Where(m => !m.Value.StartsWith("//", StringComparison.Ordinal)).Take(3).ToArray();
        return tokens.Length >= 3 && tokens[0].Value == "animated_object" && tokens[1].Value.StartsWith('"')
            ? tokens[1].Value.Trim('"')
            : throw new InvalidDataException("Missing ACT animated_object path.");
    }

    private static Dictionary<string, Stance> Parse(string text, string? ao)
    {
        var tokens = Tokens().Matches(text).Where(m => !m.Value.StartsWith("//", StringComparison.Ordinal)).ToArray();
        if (tokens.Length < 4 || tokens[0].Value != "animated_object" || tokens[2].Value != "{" ||
            ao != null && !tokens[1].Value.Trim('"').Equals(ao, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Invalid ACT animated_object header, expected '{ao}'.");
        var stances = new Dictionary<string, Stance>(StringComparer.OrdinalIgnoreCase);
        int cursor = 2;
        Visit("Unarmed", null, 0);
        return stances;

        void Visit(string name, string? parent, int depth)
        {
            if (depth > 100) throw new InvalidDataException("ACT stance depth exceeded.");
            var stance = new Stance(name, tokens[cursor++].Index + 1, parent);
            if (!stances.TryAdd(name, stance)) throw new InvalidDataException($"Duplicate stance '{name}'.");
            List<string>? values = null;
            while (cursor < tokens.Length)
            {
                var current = tokens[cursor++];
                string token = current.Value;
                if (token == "}")
                {
                    if (stance.InsertAt < 0) stance.InsertAt = current.Index;
                    return;
                }
                if (token == "stance" && cursor + 1 < tokens.Length && tokens[cursor + 1].Value == "{")
                {
                    if (stance.InsertAt < 0) stance.InsertAt = current.Index;
                    string child = tokens[cursor++].Value;
                    Visit(child, name, depth + 1);
                }
                else if (token == "{")
                {
                    int level = 1;
                    while (cursor < tokens.Length && level > 0)
                    {
                        string part = tokens[cursor++].Value;
                        level += part == "{" ? 1 : part == "}" ? -1 : 0;
                    }
                }
                else if (cursor + 1 < tokens.Length && tokens[cursor].Value == "=" && tokens[cursor + 1].Value.StartsWith('"'))
                {
                    cursor++;
                    values = [tokens[cursor++].Value.Trim('"')];
                    stance.Bindings[token] = values;
                    stance.BindingPositions[token] = current.Index;
                }
                else if (token == "then" && cursor < tokens.Length && tokens[cursor].Value.StartsWith('"'))
                    values?.Add(tokens[cursor++].Value.Trim('"'));
            }
            throw new InvalidDataException($"Unclosed ACT stance '{name}'.");
        }
    }

    internal static string RootName(string name) => name.Equals("Default", StringComparison.OrdinalIgnoreCase) ? "Unarmed" : name;

    private static string Value(ActionEntry e) => (e.Animation ?? "@" + e.Alias) +
        (e.BudgetSeconds is double budget ? ":attack_time=" + budget.ToString("R", CultureInfo.InvariantCulture) : "");

    private static List<KeyValuePair<string, ActionEntry[]>> OrderBindings(Dictionary<string, ActionEntry[]> actions)
    {
        var exact = new Dictionary<string, ActionEntry[]>(actions, StringComparer.Ordinal);
        var ordered = new List<KeyValuePair<string, ActionEntry[]>>(exact.Count);
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        void Emit(string name)
        {
            if (state.GetValueOrDefault(name) != 0) return;
            state[name] = 1;
            var entries = exact[name];
            if (entries is [{ Alias: { } target }] && exact.ContainsKey(target)) Emit(target);
            state[name] = 2;
            ordered.Add(new(name, entries));
        }
        foreach (string name in exact.Keys) Emit(name);
        return ordered;
    }

    public static byte[] Patch(ReadOnlySpan<byte> stock, RigContacts contacts, string ao) =>
        Patch(stock, contacts, ao, out _);

    internal static byte[] Patch(ReadOnlySpan<byte> stock, RigContacts contacts, string ao, out RigContacts canonical)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        if (stock.Length % 2 != 0) throw new InvalidDataException("Invalid UTF-16LE ACT.");
        string text = Encoding.Unicode.GetString(stock);
        var stances = Parse(text, ao);
        var bindings = new Dictionary<string, Dictionary<string, ActionEntry[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, actions) in contacts.Actions ?? [])
        {
            if (!AnimationPatchDocument.Token(name) || actions is null)
                throw new InvalidDataException($"Invalid ACT stance '{name}'.");
            string key = RootName(name);
            if (!stances.TryGetValue(key, out var existing))
                throw new InvalidDataException($"Unknown ACT stance '{name}'.");
            string exact = existing.Name;
            if (!bindings.TryGetValue(exact, out var target)) bindings.Add(exact, target = new(StringComparer.OrdinalIgnoreCase));
            foreach (var (action, entries) in actions)
            {
                if (!AnimationPatchDocument.Token(action) || entries is not { Length: > 0 } ||
                    entries.Any(e => e is null ||
                        string.IsNullOrWhiteSpace(e.Animation) == string.IsNullOrWhiteSpace(e.Alias) ||
                        (e.Animation is null) == (e.Alias is null) ||
                        !AnimationPatchDocument.Token(e.Animation ?? e.Alias) ||
                        e.Alias is not null && (entries.Length != 1 || e.BudgetSeconds is not null) ||
                        (e.BudgetSeconds is double b && (!double.IsFinite(b) || b <= 0))))
                    throw new InvalidDataException($"Invalid ACT action '{exact}/{action}'.");
                if (!target.TryAdd(action, entries)) throw new InvalidDataException($"Duplicate ACT action '{exact}/{action}'.");
            }
        }
        canonical = contacts with { Actions = bindings };
        var edits = new Dictionary<int, StringBuilder>();
        foreach (var (name, actions) in bindings)
        {
            var stance = stances[RootName(name)];
            foreach (var (action, _) in actions)
            {
                if (stance.Bindings.Keys.Any(k => k.Equals(action, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"ACT action '{stance.Name}/{action}' already exists.");
                for (var ancestor = stance.Parent is null ? null : stances[stance.Parent]; ancestor != null;
                    ancestor = ancestor.Parent is null ? null : stances[ancestor.Parent])
                {
                    var ancestorKeys = bindings.TryGetValue(ancestor.Name, out var added)
                        ? ancestor.Bindings.Keys.Concat(added.Keys)
                        : ancestor.Bindings.Keys;
                    if (ancestorKeys.FirstOrDefault(k => k.Equals(action, StringComparison.OrdinalIgnoreCase) && !k.Equals(action, StringComparison.Ordinal)) is { } clash)
                        throw new InvalidDataException($"ACT action '{stance.Name}/{action}' conflicts in casing with inherited '{ancestor.Name}/{clash}'.");
                }
            }
            // Insert after the stance's own stock bindings and before its child stances so client parse-order aliases resolve.
            int insertAt = stance.InsertAt;
            int lineStart = insertAt;
            while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t') --lineStart;
            bool ownLine = lineStart == 0 || text[lineStart - 1] == '\n';
            string indent = ownLine ? text[lineStart..insertAt] + (text[insertAt] == '}' ? "\t" : "") : "\t";
            int keyPos = ownLine ? lineStart : insertAt;
            if (!edits.TryGetValue(keyPos, out var body))
            {
                edits.Add(keyPos, body = new());
                if (!ownLine) body.Append("\r\n");
            }
            foreach (var (action, entries) in OrderBindings(actions))
            {
                body.Append(indent).Append(action).Append(" = \"")
                    .AppendJoin("\";\r\n" + indent + "then \"", entries.Select(Value)).Append("\";\r\n");
            }
        }
        foreach (var edit in edits.OrderByDescending(e => e.Key)) text = text.Insert(edit.Key, edit.Value.ToString());
        byte[] result = Encoding.Unicode.GetBytes(text);
        Verify(result, ao, canonical);
        return result;
    }

    public static void Verify(ReadOnlySpan<byte> act, string? ao = null, RigContacts? contacts = null)
    {
        if (act.Length % 2 != 0) throw new InvalidDataException("Invalid UTF-16LE ACT.");
        var stances = Parse(Encoding.Unicode.GetString(act), ao);
        foreach (var (name, actions) in contacts?.Actions ?? [])
            foreach (var (action, entries) in actions)
            {
                string key = RootName(name);
                if (!stances.TryGetValue(key, out var stance) || !stance.Bindings.TryGetValue(action, out var actual) ||
                    !actual.SequenceEqual(entries.Select(Value)))
                    throw new InvalidDataException($"ACT binding mismatch for '{name}/{action}'.");
                foreach (var entry in entries)
                {
                    if (entry.Alias is not null && (entries.Length != 1 || entry.BudgetSeconds is not null))
                        throw new InvalidDataException($"Invalid ACT alias entry for '{name}/{action}'.");
                    var seen = new HashSet<string>(StringComparer.Ordinal) { action };
                    int referencerPos = stance.BindingPositions[action];
                    Stance referencerStance = stance;
                    for (string? alias = entry.Alias; alias != null;)
                    {
                        if (!seen.Add(alias)) throw new InvalidDataException($"Cyclic ACT alias '{alias}'.");
                        Stance? current = referencerStance;
                        int limitPos = referencerPos;
                        while (current != null && !current.Bindings.ContainsKey(alias))
                        {
                            limitPos = current.Start;
                            current = current.Parent is null ? null : stances[current.Parent];
                        }
                        if (current == null) throw new InvalidDataException($"Unknown ACT alias '{alias}'.");
                        int targetPos = current.BindingPositions[alias];
                        if (targetPos > limitPos)
                            throw new InvalidDataException($"Forward ACT alias '{alias}' appears after '{name}/{action}'.");
                        string first = current.Bindings[alias][0];
                        referencerPos = targetPos;
                        referencerStance = current;
                        alias = first.StartsWith('@') ? first[1..].Split(':')[0] : null;
                    }
                }
            }
    }

    [GeneratedRegex(@"\bview_name\s*=\s*""([^""]+)""")]
    private static partial Regex ViewNames();
    [GeneratedRegex(@"(?m)^\uFEFF?AnimationController\s*\{")]
    private static partial Regex Controller();
    [GeneratedRegex(@"(?m)^[ \t]*metadata\s*=\s*""[^""]*""[^\r\n]*\r?\n")]
    private static partial Regex MetadataLine();
    [GeneratedRegex(@"(?m)^Melee\s*\{\s*animations\s*=\s*'\s*\[")]
    private static partial Regex Melee();

    public static byte[] PatchController(ReadOnlySpan<byte> stock, RigContacts rig, IReadOnlyDictionary<string, int> lengths)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(lengths);
        if (stock.Length % 2 != 0) throw new InvalidDataException("Invalid UTF-16LE animation controller.");
        string text = Encoding.Unicode.GetString(stock);
        string[] existingViews = ViewNames().Matches(text).Select(m => m.Groups[1].Value).ToArray();
        var viewsCi = new HashSet<string>(existingViews, StringComparer.OrdinalIgnoreCase);
        var viewsExact = new HashSet<string>(existingViews, StringComparer.Ordinal);
        var lengthsCi = new HashSet<string>(lengths.Keys, StringComparer.OrdinalIgnoreCase);
        var lengthsExact = new Dictionary<string, int>(lengths, StringComparer.Ordinal);
        foreach (string clipName in (rig.Clips ?? []).Keys)
            if (viewsCi.Contains(clipName))
                throw new InvalidDataException($"Animation clip '{clipName}' conflicts with an existing view.");
        var lines = new StringBuilder();
        foreach (var (name, view) in rig.Views ?? [])
        {
            if (!AnimationPatchDocument.Token(name) || view is null || !AnimationPatchDocument.Token(view.Source) ||
                !viewsCi.Add(name) || lengthsCi.Contains(name) || !lengthsExact.TryGetValue(view.Source, out int length) ||
                length <= 0 || view.BeginMs < 0 || view.BeginMs >= length ||
                (view.EndMs is int end && (end <= view.BeginMs || end > length)))
                throw new InvalidDataException($"Duplicate or out-of-range view '{name}' of '{view?.Source}'.");
            viewsExact.Add(name);
            lines.Append("\tview_of = \"").Append(view.Source).Append("\"\r\n\t\tview_name = \"").Append(name).Append("\"\r\n");
            if (view.BeginMs != 0) lines.Append(CultureInfo.InvariantCulture, $"\t\tview_begin = {view.BeginMs}\r\n");
            if (view.EndMs != null) lines.Append(CultureInfo.InvariantCulture, $"\t\tview_end = {view.EndMs}\r\n");
        }
        foreach (var actions in (rig.Actions ?? []).Values)
            foreach (var e in actions.Values.SelectMany(entries => entries))
                if (e.Animation is { } target && !lengthsExact.ContainsKey(target) && !viewsExact.Contains(target))
                    throw new InvalidDataException($"Unknown animation or view '{target}'.");
        if (lines.Length > 0)
        {
            var match = Controller().Match(text);
            int blockEnd = match.Success ? text.IndexOf("\n}", match.Index, StringComparison.Ordinal) : -1;
            if (blockEnd < 0) throw new InvalidDataException("Missing AnimationController block.");
            var meta = MetadataLine().Match(text, match.Index, blockEnd - match.Index);
            int insert = meta.Success ? meta.Index + meta.Length : blockEnd + 1;
            text = text.Insert(insert, lines.ToString());
        }
        if (rig.MeleeWindows is { Count: > 0 })
        {
            var match = Melee().Match(text);
            if (!match.Success) throw new InvalidDataException("Missing Melee animations array.");
            int index = match.Index + match.Length;
            // RapidJSON in the client requires decimal float literals (IsDouble) for Melee pattern numbers.
            static string JsonFloat(double value)
            {
                string s = value.ToString("R", CultureInfo.InvariantCulture);
                return s.Contains('.') || s.Contains('E') || s.Contains('e') ? s : s + ".0";
            }
            // NoWind.ao stores normalized progress and requires a pattern shape. Use the
            // stock Witch right-facing cone for windows without authored geometry.
            var added = new StringBuilder();
            bool firstClip = true;
            foreach (var pair in rig.MeleeWindows)
            {
                if (!AnimationPatchDocument.Token(pair.Key) || !lengthsExact.TryGetValue(pair.Key, out int clipLength) || clipLength <= 0)
                    throw new InvalidDataException($"Unknown or zero-length melee clip '{pair.Key}'.");
                if (pair.Value is not { Length: > 0 } || pair.Value.Any(w => w is not { Length: 2 } ||
                    !w.All(double.IsFinite) || w[0] < 0 || w[1] < w[0] || w[1] > clipLength))
                    throw new InvalidDataException($"Invalid melee windows for '{pair.Key}'.");
                var ordered = pair.Value.OrderBy(w => w[0]).ThenBy(w => w[1]).ToArray();
                for (int i = 1; i < ordered.Length; ++i)
                    if (ordered[i][1] < ordered[i - 1][1])
                        throw new InvalidDataException($"Melee windows for '{pair.Key}' end out of start order.");
                if (!firstClip) added.Append(',');
                firstClip = false;
                added.Append("{\"name\":").Append(JsonSerializer.Serialize(pair.Key)).Append(",\"melee_data\":{\"damage_patterns\":[");
                for (int i = 0; i < ordered.Length; ++i)
                {
                    if (i > 0) added.Append(',');
                    added.Append("{\"shape\":\"Cone\",\"key_frames\":[[")
                        .Append(JsonFloat(ordered[i][0] / clipLength)).Append(",0.0],[")
                        .Append(JsonFloat(ordered[i][1] / clipLength))
                        .Append(",1.0]],\"direction\":\"Right\",\"width\":50.0,\"angle\":1.134,\"length\":150.0}");
                }
                added.Append("]}}");
            }
            text = text.Insert(index, added.ToString() + (text.AsSpan(index).TrimStart().StartsWith("]", StringComparison.Ordinal) ? "" : ","));
        }
        return Encoding.Unicode.GetBytes(text);
    }
}
