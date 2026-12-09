// Licensed under the MIT License.

using System.Reflection;

namespace PrCopilot.Services;

internal static class SkillInstaller
{
    private static readonly IReadOnlyDictionary<string, string> Resources = new Dictionary<string, string>
    {
        ["pr-monitor"] = "PrCopilot.Skills.PrMonitor.md",
        ["gh-inbox"] = "PrCopilot.Skills.GhInbox.md"
    };

    public static IReadOnlyList<string> Install(Assembly assembly, string copilotHome)
    {
        var installed = new List<string>();
        foreach (var (skill, resource) in Resources)
        {
            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Embedded skill resource is missing: {resource}");
            var directory = Path.Combine(copilotHome, "skills", skill);
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "SKILL.md");
            var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    stream.CopyTo(file);
                    file.Flush(true);
                }
                File.Move(temporary, target, overwrite: true);
                installed.Add(target);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        return installed;
    }
}
