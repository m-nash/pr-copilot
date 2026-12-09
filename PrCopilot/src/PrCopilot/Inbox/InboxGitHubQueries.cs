// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal static class InboxGitHubQueries
{
    private const string Actor = "author { login __typename }";
    private const string Reviewer = """
        requestedReviewer {
          __typename
          ... on User { login }
          ... on Team { slug organization { login } }
          ... on Bot { login }
          ... on Mannequin { login }
        }
        """;
    private const string PageInfo = "pageInfo { hasNextPage endCursor }";
    private const string SubjectFields = """
        id number title body url state createdAt updatedAt lastEditedAt author { login __typename } editor { login __typename }
        """;
    private const string CommentFields = """
        id body url createdAt updatedAt lastEditedAt author { login __typename } editor { login __typename }
        """;

    public static string Document(InboxGitHubQuery query) => query switch
    {
        InboxGitHubQuery.Subject => $$"""
            query InboxSubject($owner: String!, $name: String!, $number: Int!) {
              viewer { databaseId login }
              repository(owner: $owner, name: $name) {
                nameWithOwner
                subject: issueOrPullRequest(number: $number) {
                  __typename
                  ... on Issue { {{SubjectFields}} }
                  ... on PullRequest { {{SubjectFields}} headRefOid merged }
                }
              }
            }
            """,
        InboxGitHubQuery.Comments => $$"""
            query InboxComments($owner: String!, $name: String!, $number: Int!, $after: String) {
              viewer { databaseId login }
              repository(owner: $owner, name: $name) {
                nameWithOwner
                subject: issueOrPullRequest(number: $number) {
                  ... on Issue { id comments(first: 100, after: $after) { nodes { {{CommentFields}} } {{PageInfo}} } }
                  ... on PullRequest { id comments(first: 100, after: $after) { nodes { {{CommentFields}} } {{PageInfo}} } }
                }
              }
            }
            """,
        InboxGitHubQuery.Reviews => PullRequest("InboxReviews", $$"""
            reviews(first: 100, after: $after) {
              nodes { id body url state createdAt updatedAt lastEditedAt submittedAt {{Actor}} editor { login __typename } commit { oid } }
              {{PageInfo}}
            }
            """),
        InboxGitHubQuery.ReviewRequests => PullRequest("InboxReviewRequests", $$"""
            reviewRequests(first: 100, after: $after) {
              nodes { id asCodeOwner {{Reviewer}} }
              {{PageInfo}}
            }
            """),
        InboxGitHubQuery.Timeline => PullRequest("InboxTimeline", $$"""
            timelineItems(first: 100, after: $after, itemTypes: [REVIEW_REQUESTED_EVENT, REVIEW_REQUEST_REMOVED_EVENT]) {
              nodes {
                __typename
                ... on ReviewRequestedEvent { id createdAt actor { login __typename } {{Reviewer}} }
                ... on ReviewRequestRemovedEvent { id createdAt actor { login __typename } {{Reviewer}} }
              }
              {{PageInfo}}
            }
            """),
        InboxGitHubQuery.ReviewCommentEdits => $$"""
            query InboxReviewCommentEdits($ids: [ID!]!) {
              viewer { databaseId login }
              nodes(ids: $ids) {
                __typename
                ... on PullRequestReviewComment { {{CommentFields}} }
              }
            }
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(query))
    };

    private static string PullRequest(string operation, string fields) => $$"""
        query {{operation}}($owner: String!, $name: String!, $number: Int!, $after: String) {
          viewer { databaseId login }
          repository(owner: $owner, name: $name) {
            nameWithOwner
            subject: pullRequest(number: $number) { id {{fields}} }
          }
        }
        """;
}
