// Licensed under the MIT License.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PrCopilot.Inbox;

/// <summary>
/// Edits the rules in a profile's options.json for gh_inbox_rules. Other settings keep their values; rules still under
/// the legacy autoReview.rules move to the top-level list with action autoReview on the first edit.
/// </summary>
internal static class InboxRuleFile
{
    public const string FileName = "options.json";
    public const string TriageRulesFileName = "triage-rules.md";

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed record Change(string Path, string? OriginalText, string Text, string Summary);

    public sealed record Listing(string OptionsPath, string TriageRulesPath, bool TriageRulesExists, List<ListedRule> Rules);

    public sealed record ListedRule(string Source, InboxRule Rule);

    public static Listing List(string profileDirectory)
    {
        var path = System.IO.Path.Combine(profileDirectory, FileName);
        var options = File.Exists(path) ? InboxJson.Deserialize<InboxOptions>(File.ReadAllText(path)) : new InboxOptions();
        var triage = System.IO.Path.Combine(profileDirectory, TriageRulesFileName);
        return new Listing(path, triage, File.Exists(triage),
        [
            .. options.Rules.Select(rule => new ListedRule("rules", rule)),
            .. options.AutoReview.Rules.Select(rule => new ListedRule("autoReview.rules",
                rule with { Action = InboxRule.AutoReviewAction }))
        ]);
    }

    public static Change Upsert(string profileDirectory, string ruleJson)
    {
        var rule = InboxJson.Deserialize<InboxRule>(ruleJson);
        rule.Validate();
        if (rule.Action == null)
            throw new ArgumentException($"Rule '{rule.Name}' needs an action, such as {InboxRule.AutoReviewAction}.");
        var (path, original, root, rules, moved) = Load(profileDirectory);
        var node = JsonSerializer.SerializeToNode(rule, InboxJson.Options)!;
        var index = IndexOf(rules, rule.Name);
        string summary;
        if (index < 0)
        {
            rules.Add(node);
            summary = $"Add rule '{rule.Name}' to {path}:\n{node.ToJsonString(Indented)}";
        }
        else
        {
            var before = rules[index]!.ToJsonString(Indented);
            rules[index] = node;
            summary = $"Replace rule '{rule.Name}' in {path}.\nBefore:\n{before}\nAfter:\n{node.ToJsonString(Indented)}";
        }
        return Finish(path, original, root, summary, moved);
    }

    public static Change Remove(string profileDirectory, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var (path, original, root, rules, moved) = Load(profileDirectory);
        var index = IndexOf(rules, name);
        if (index < 0)
            throw new ArgumentException($"There is no rule named '{name}' in {path}.");
        var removed = rules[index]!.ToJsonString(Indented);
        rules.RemoveAt(index);
        return Finish(path, original, root, $"Remove rule '{name}' from {path}:\n{removed}", moved);
    }

    public static void Apply(Change change)
    {
        var current = File.Exists(change.Path) ? File.ReadAllText(change.Path) : null;
        if (current != change.OriginalText)
            throw new InvalidOperationException($"{change.Path} changed after this rule change was prepared. Run gh_inbox_rules again.");
        var temporary = change.Path + ".tmp";
        File.WriteAllText(temporary, change.Text);
        File.Move(temporary, change.Path, overwrite: true);
    }

    private static (string Path, string? Original, JsonObject Root, JsonArray Rules, int Moved) Load(string profileDirectory)
    {
        if (!Directory.Exists(profileDirectory))
            throw new ArgumentException("The inbox profile does not exist yet. Start the inbox first.");
        var path = System.IO.Path.Combine(profileDirectory, FileName);
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = original == null ? new JsonObject() :
            JsonNode.Parse(original) as JsonObject ?? throw new ArgumentException($"{path} must contain a JSON object.");
        var rules = Array(root, "rules");
        var moved = 0;
        if (Property(root, "autoReview") is { } autoReviewKey && root[autoReviewKey] is JsonObject autoReview &&
            Property(autoReview, "rules") is { } legacyKey)
        {
            if (autoReview[legacyKey] is not JsonArray legacy)
                throw new ArgumentException($"autoReview.rules in {path} must be a list.");
            foreach (var entry in legacy.ToList())
            {
                legacy.Remove(entry);
                if (entry is JsonObject rule && Property(rule, "action") == null)
                    rule["action"] = InboxRule.AutoReviewAction;
                rules.Add(entry);
                moved++;
            }
            autoReview.Remove(legacyKey);
        }
        return (path, original, root, rules, moved);
    }

    private static Change Finish(string path, string? original, JsonObject root, string summary, int moved)
    {
        var text = root.ToJsonString(Indented) + Environment.NewLine;
        InboxJson.Deserialize<InboxOptions>(text).Validate();
        if (moved > 0)
            summary += $"\nThis also moves {moved} rule{(moved == 1 ? "" : "s")} from autoReview.rules into rules with action {InboxRule.AutoReviewAction}.";
        return new Change(path, original, text, summary);
    }

    private static JsonArray Array(JsonObject root, string name)
    {
        if (Property(root, name) is not { } key)
        {
            var created = new JsonArray();
            root[name] = created;
            return created;
        }
        return root[key] as JsonArray ?? throw new ArgumentException($"{name} must be a list.");
    }

    private static int IndexOf(JsonArray rules, string name)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            if (rules[i] is JsonObject rule && Property(rule, "name") is { } key && rule[key] is JsonValue value &&
                value.TryGetValue<string>(out var existing) && string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    // options.json is read case-insensitively, so edits must find a key however it was capitalized.
    private static string? Property(JsonObject value, string name) =>
        value.Select(pair => pair.Key).FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
}
