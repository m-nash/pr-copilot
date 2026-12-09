// Licensed under the MIT License.

using System.Globalization;
using System.Text;

namespace PrCopilot.Inbox;

internal static class InboxGitHubValidator
{
    public static string Create(InboxAccount account, string path, string httpDate)
    {
        ValidateDate(httpDate);
        return $"v1.{Scope(account, path)}.{Convert.ToBase64String(Encoding.ASCII.GetBytes(httpDate))}";
    }

    public static string? Header(InboxAccount account, string path, string? validator)
    {
        if (validator == null || validator.Length > 1024)
            return null;
        var parts = validator.Split('.');
        if (parts.Length != 3 || parts[0] != "v1" || parts[1] != Scope(account, path))
            return null;
        try
        {
            var date = Encoding.ASCII.GetString(Convert.FromBase64String(parts[2]));
            ValidateDate(date);
            return date;
        }
        catch (FormatException ex)
        {
            throw new InboxGitHubException("The saved notification validator is malformed.", innerException: ex);
        }
    }

    private static string Scope(InboxAccount account, string path) =>
        InboxJson.Hash($"{account.Host.ToLowerInvariant()}\n{account.Id}\n{account.Login.ToLowerInvariant()}\n{path}");

    private static void ValidateDate(string date)
    {
        if (!DateTimeOffset.TryParseExact(date, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            throw new InboxGitHubException("GitHub returned an invalid Last-Modified HTTP date.");
    }
}
