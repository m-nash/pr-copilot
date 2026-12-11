// Licensed under the MIT License.

using System.Text.Json;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxRuleFileTests
{
    private const string AutoPr = """
        {"name":"autopr","authors":["azure-sdk-automation"],"titlePattern":"^\\[AutoPR ","repositories":["Azure/azure-sdk-for-net"]}
        """;

    [Fact]
    public void UpsertMovesLegacyRulesAndKeepsOtherSettings()
    {
        using var workspace = new InboxTestWorkspace();
        var path = WriteOptions(workspace,
            """{"workerCommand":["cop"],"autoReview":{"enabled":true,"model":"m1","rules":[""" + AutoPr + "]}}");
        Assert.Equal("autoReview.rules", Assert.Single(InboxRuleFile.List(workspace.DirectoryPath).Rules).Source);

        var change = InboxRuleFile.Upsert(workspace.DirectoryPath, Rule("second", "^Second "));
        InboxRuleFile.Apply(change);

        Assert.StartsWith("Add rule 'second'", change.Summary);
        Assert.Contains("moves 1 rule from autoReview.rules", change.Summary);
        var options = InboxJson.Deserialize<InboxOptions>(File.ReadAllText(path));
        Assert.Equal(["cop"], options.WorkerCommand);
        Assert.Equal("m1", options.AutoReview.Model);
        Assert.Empty(options.AutoReview.Rules);
        Assert.Equal(["autopr", "second"], options.Rules.Select(rule => rule.Name));
        Assert.All(options.Rules, rule => Assert.Equal(InboxRule.AutoReviewAction, rule.Action));
        Assert.All(InboxRuleFile.List(workspace.DirectoryPath).Rules, listed => Assert.Equal("rules", listed.Source));
    }

    [Fact]
    public void UpsertReplacesTheRuleWithTheSameName()
    {
        using var workspace = new InboxTestWorkspace();
        var path = WriteOptions(workspace, $$"""{"rules":[{{Rule("autopr", "^Old ")}}]}""");

        var change = InboxRuleFile.Upsert(workspace.DirectoryPath, Rule("AutoPR", "^New "));
        InboxRuleFile.Apply(change);

        Assert.StartsWith("Replace rule 'AutoPR'", change.Summary);
        Assert.Contains("^Old ", change.Summary);
        Assert.Equal("^New ", Assert.Single(InboxJson.Deserialize<InboxOptions>(File.ReadAllText(path)).Rules).TitlePattern);
    }

    [Fact]
    public void ChangesThatWouldBreakTheOptionsAreRejectedBeforeWriting()
    {
        using var workspace = new InboxTestWorkspace();
        var original = $$"""{"autoReview":{"enabled":true},"rules":[{{Rule("autopr", "^\\[AutoPR ")}}]}""";
        var path = WriteOptions(workspace, original);

        Assert.Throws<ArgumentException>(() => InboxRuleFile.Remove(workspace.DirectoryPath, "autopr"));
        Assert.Throws<ArgumentException>(() => InboxRuleFile.Remove(workspace.DirectoryPath, "missing"));
        Assert.Throws<ArgumentException>(() => InboxRuleFile.Upsert(workspace.DirectoryPath, AutoPr));
        Assert.Throws<ArgumentException>(() => InboxRuleFile.Upsert(workspace.DirectoryPath, Rule("loose", "AutoPR")));
        Assert.Throws<JsonException>(() => InboxRuleFile.Upsert(workspace.DirectoryPath, Rule("typo", "^X ").Replace("\"authors\"", "\"author\"")));
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void ApplyRefusesAFileThatChangedAfterTheChangeWasPrepared()
    {
        using var workspace = new InboxTestWorkspace();
        var change = InboxRuleFile.Upsert(workspace.DirectoryPath, Rule("autopr", "^\\[AutoPR "));
        var path = WriteOptions(workspace, """{"workerCommand":["cop"]}""");

        Assert.Throws<InvalidOperationException>(() => InboxRuleFile.Apply(change));
        Assert.Equal("""{"workerCommand":["cop"]}""", File.ReadAllText(path));
    }

    private static string Rule(string name, string titlePattern) => JsonSerializer.Serialize(new
    {
        name,
        action = InboxRule.AutoReviewAction,
        authors = new[] { "azure-sdk-automation" },
        titlePattern,
        repositories = new[] { "Azure/azure-sdk-for-net" }
    });

    private static string WriteOptions(InboxTestWorkspace workspace, string json)
    {
        var path = Path.Combine(workspace.DirectoryPath, InboxRuleFile.FileName);
        File.WriteAllText(path, json);
        return path;
    }
}
