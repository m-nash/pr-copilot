// Licensed under the MIT License.

using System.Collections.Concurrent;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal sealed class InboxGitHubFakeTransport : IInboxGitHubTransport
{
    public InboxAccount Account { get; set; } = InboxGitHubFixtures.Account;
    public Dictionary<string, object?> Subject { get; set; } = InboxGitHubFixtures.Subject();
    public ConcurrentQueue<InboxGitHubRequest> Requests { get; } = new();
    public Dictionary<string, Queue<InboxGitHubResponse>> Responses { get; } = new(StringComparer.Ordinal);
    public Func<InboxGitHubRequest, CancellationToken, Task<InboxGitHubResponse>>? OnSend { get; set; }

    public void Enqueue(string key, params InboxGitHubResponse[] responses) => Responses[key] = new(responses);
    public void Enqueue(InboxGitHubQuery query, params InboxGitHubResponse[] responses) => Enqueue(query.ToString(), responses);

    public Task<InboxGitHubResponse> SendAsync(InboxGitHubRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Enqueue(request);
        return OnSend?.Invoke(request, cancellationToken) ?? Task.FromResult(Respond(request));
    }

    public InboxGitHubResponse Respond(InboxGitHubRequest request)
    {
        var key = request.Query?.ToString() ?? request.Path;
        if (Responses.TryGetValue(key, out var responses))
        {
            if (responses.Count == 0)
                throw new InvalidOperationException($"Unexpected extra fake request: {key}");
            return responses.Dequeue();
        }
        if (request.Query == InboxGitHubQuery.Subject)
            return InboxGitHubFixtures.Graph(Subject, Account);
        if (request.Query?.ToString() == "ReviewCommentEdits")
        {
            var ids = (string[])request.Variables["ids"]!;
            return InboxGitHubFixtures.ReviewCommentNodes(ids.Select(id =>
                InboxGitHubFixtures.Comment(id, "@reviewer look at this")).ToArray());
        }
        if (request.Query is { } query)
            return InboxGitHubFixtures.Page(query, [], account: Account, subjectId: (string)Subject["id"]!);
        if (request.Path == "/user")
            return InboxGitHubFixtures.Json(new { id = long.Parse(Account.Id), login = Account.Login, type = "User" });
        if (request.Path.StartsWith("/notifications?", StringComparison.Ordinal) ||
            request.Path.StartsWith("/user/teams?", StringComparison.Ordinal) ||
            request.Path.Contains("/comments?", StringComparison.Ordinal))
            return InboxGitHubFixtures.Json(Array.Empty<object>());
        throw new InvalidOperationException($"Unexpected fake endpoint: {key}");
    }
}
