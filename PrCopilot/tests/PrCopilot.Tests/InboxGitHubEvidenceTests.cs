// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxGitHubEvidenceTests
{
    [Fact]
    public async Task StickyMentionReasonAndGenericUpdatesAreNotNewSignals()
    {
        var transport = new InboxGitHubFakeTransport();
        var client = new InboxGitHubClient(transport);
        var first = await client.GetEvidenceAsync(InboxGitHubFixtures.Account, InboxGitHubFixtures.Notification(), CancellationToken.None);
        transport.Subject["updatedAt"] = InboxGitHubFixtures.Time(60);
        var second = await client.GetEvidenceAsync(InboxGitHubFixtures.Account,
            InboxGitHubFixtures.Notification() with { UpdatedAt = InboxGitHubFixtures.Time(60) }, CancellationToken.None);
        Assert.Empty(first.Signals);
        Assert.Empty(second.Signals);
        Assert.Equal(first.Fingerprint(), second.Fingerprint());
        Assert.Equal("subject-node", second.Id);
        Assert.Equal("author", second.Author);
        Assert.True(second.IsComplete);
    }

    [Fact]
    public async Task ReadsAllConversationAndRequestPagesIncludingAutomatedReviews()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@reviewer body request") };
        transport.Enqueue(InboxGitHubQuery.Comments,
            InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [InboxGitHubFixtures.Comment("comment-1")], true, "comments-1"),
            InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [InboxGitHubFixtures.Comment("comment-2")], cursor: "comments-2"));
        transport.Enqueue(InboxGitHubQuery.Reviews,
            InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews, [InboxGitHubFixtures.Review()], true, "reviews-1"),
            InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews,
                [InboxGitHubFixtures.Review("bot-review", "copilot[bot]", body: "@reviewer automated findings", actorType: "Bot")], cursor: "reviews-2"));
        transport.Enqueue(InboxGitHubQuery.Timeline,
            InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline, [InboxGitHubFixtures.Event("old", 1)], true, "timeline-1"),
            InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline, [InboxGitHubFixtures.Event("new", 5)], cursor: "timeline-2"));
        transport.Enqueue(InboxGitHubQuery.ReviewRequests,
            InboxGitHubFixtures.Page(InboxGitHubQuery.ReviewRequests,
                [InboxGitHubFixtures.Request("another-request", reviewer: InboxGitHubFixtures.UserReviewer("another"))], true, "requests-1"),
            InboxGitHubFixtures.Page(InboxGitHubQuery.ReviewRequests, [InboxGitHubFixtures.Request()], cursor: "requests-2"));
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath,
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("thread-comment-1") }, new()
            {
                ["Link"] = $"<https://api.github.com{InboxGitHubFixtures.ReviewCommentPath}&page=2>; rel=\"next\""
            }));
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath + "&page=2",
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("thread-comment-2") }));
        var evidence = await Read(transport);
        Assert.Equal(6, evidence.Signals.Count(signal => signal.Kind == InboxSignalKind.PersonalMention));
        Assert.Equal("review-request:new", Assert.Single(evidence.Signals, signal =>
            signal.Kind == InboxSignalKind.ReReviewRequest && signal.IsActive).Id);
        var bot = Assert.Single(evidence.Reviews, review => review.Author == "copilot[bot]");
        Assert.Equal("@reviewer automated findings", bot.Body);
        Assert.Equal(InboxGitHubFixtures.Head, bot.CommitSha);
        Assert.Contains("#pullrequestreview-bot-review", bot.Url, StringComparison.Ordinal);
        foreach (var query in new[] { InboxGitHubQuery.Comments, InboxGitHubQuery.Reviews, InboxGitHubQuery.Timeline, InboxGitHubQuery.ReviewRequests })
        {
            var calls = transport.Requests.Where(request => request.Query == query).ToArray();
            Assert.Equal(2, calls.Length);
            Assert.Null(calls[0].Variables["after"]);
            Assert.NotNull(calls[1].Variables["after"]);
        }
    }

    [Theory]
    [InlineData("body")]
    [InlineData("comment")]
    [InlineData("review")]
    [InlineData("thread")]
    public async Task MentionEditsProduceNewContentRevisionWithoutNewSourceIdentity(string source)
    {
        var firstTransport = MentionTransport(source, "old text", 1);
        var first = await Read(firstTransport);
        Assert.Empty(first.Signals);
        var second = await Read(MentionTransport(source, "@ReViEwEr new request", 4));
        var third = await Read(MentionTransport(source, "@reviewer revised request", 7));
        var edited = Assert.Single(second.Signals);
        var editedAgain = Assert.Single(third.Signals);
        Assert.Equal(InboxSignalKind.PersonalMention, edited.Kind);
        Assert.Equal(InboxGitHubFixtures.Time(4), edited.CreatedAt);
        Assert.Equal(edited.Id, editedAgain.Id);
        Assert.NotEqual(edited.Revision, editedAgain.Revision);
        Assert.NotEqual(edited.Key, editedAgain.Key);
    }

    [Fact]
    public async Task GenericSubjectUpdateDoesNotChangeExistingBodyMentionRevisionOrTime()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@reviewer existing request") };
        var first = await Read(transport);
        transport.Subject["updatedAt"] = InboxGitHubFixtures.Time(200);
        var second = await Read(transport);
        Assert.Equal(Assert.Single(first.Signals), Assert.Single(second.Signals));
        Assert.Equal(first.Fingerprint(), second.Fingerprint());
    }

    [Theory]
    [InlineData("@ReViEwEr, please", 1)]
    [InlineData("(@reviewer) please", 1)]
    [InlineData("@reviewer2", 0)]
    [InlineData("@reviewer-other", 0)]
    [InlineData("@reviewer_other", 0)]
    [InlineData("email@reviewer", 0)]
    [InlineData("é@reviewer", 0)]
    [InlineData("@@reviewer", 0)]
    [InlineData("https://example.invalid/@reviewer", 0)]
    public async Task PersonalMentionsRespectExactCaseInsensitiveLoginBoundaries(string body, int count)
    {
        var evidence = await Read(new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject(body) });
        Assert.Equal(count, evidence.Signals.Count(signal => signal.Kind == InboxSignalKind.PersonalMention));
    }

    [Theory]
    [InlineData("`@reviewer`")]
    [InlineData("```\n@reviewer\n```")]
    [InlineData("~~~text\n@reviewer\n~~~")]
    [InlineData("> @reviewer")]
    [InlineData("> quoted paragraph\n@reviewer lazy continuation")]
    [InlineData("    @reviewer")]
    [InlineData("\\@reviewer")]
    [InlineData("<!-- @reviewer -->")]
    public async Task QuotedMentionsAreVisibleUncertaintyNotFreshPersonalRequests(string body)
    {
        var evidence = await Read(new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject(body) });
        Assert.Equal(InboxSignalKind.Uncertain, Assert.Single(evidence.Signals).Kind);
        Assert.False(evidence.IsComplete);
        Assert.Contains(evidence.ContextNotes, note => note.Contains("quoted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DirectOccurrenceWinsOverQuotedOccurrenceInSameSource()
    {
        var evidence = await Read(new InboxGitHubFakeTransport
        {
            Subject = InboxGitHubFixtures.Subject("`@reviewer` was quoted; @reviewer please answer.")
        });
        Assert.Equal(InboxSignalKind.PersonalMention, Assert.Single(evidence.Signals).Kind);
    }

    [Fact]
    public async Task SelfMentionsAreFilteredButOwnPrAuthorIsSuppliedToStore()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@reviewer self") };
        transport.Subject["author"] = InboxGitHubFixtures.Actor("REVIEWER");
        transport.Enqueue(InboxGitHubQuery.Comments, InboxGitHubFixtures.Page(InboxGitHubQuery.Comments,
            [InboxGitHubFixtures.Comment("self", author: "reviewer"), InboxGitHubFixtures.Comment("other")]));
        var evidence = await Read(transport);
        Assert.Equal("REVIEWER", evidence.Author);
        Assert.Contains("other", Assert.Single(evidence.Signals).Id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtherPeopleCanMentionUserOnTheirOwnIssue()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject(pullRequest: false) };
        transport.Subject["author"] = InboxGitHubFixtures.Actor("reviewer");
        var comment = InboxGitHubFixtures.Comment("issue-comment");
        comment["url"] = ((string)comment["url"]!).Replace("/pull/", "/issues/", StringComparison.Ordinal);
        transport.Enqueue(InboxGitHubQuery.Comments, InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [comment]));
        var evidence = await new InboxGitHubClient(transport).GetEvidenceAsync(InboxGitHubFixtures.Account,
            InboxGitHubFixtures.Notification(pullRequest: false), CancellationToken.None);
        Assert.False(evidence.IsPullRequest);
        Assert.Equal("reviewer", evidence.Author);
        Assert.Equal(InboxSignalKind.PersonalMention, Assert.Single(evidence.Signals).Kind);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task MissingMentionAuthorIsUncertainInsteadOfAssumedToBeSomebodyElse()
    {
        var transport = new InboxGitHubFakeTransport();
        var comment = InboxGitHubFixtures.Comment("deleted-author");
        comment["author"] = null;
        transport.Enqueue(InboxGitHubQuery.Comments, InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [comment]));
        var evidence = await Read(transport);
        Assert.False(evidence.IsComplete);
        Assert.Equal(InboxSignalKind.Uncertain, Assert.Single(evidence.Signals).Kind);
    }

    [Fact]
    public async Task AnotherEditorCanMentionUserInTheirOwnIssueBody()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@reviewer please answer", pullRequest: false) };
        transport.Subject["author"] = InboxGitHubFixtures.Actor("reviewer");
        transport.Subject["lastEditedAt"] = InboxGitHubFixtures.Time(5);
        transport.Subject["editor"] = InboxGitHubFixtures.Actor("editor");
        var evidence = await new InboxGitHubClient(transport).GetEvidenceAsync(InboxGitHubFixtures.Account,
            InboxGitHubFixtures.Notification(pullRequest: false), CancellationToken.None);
        Assert.Equal("reviewer", evidence.Author);
        var signal = Assert.Single(evidence.Signals);
        Assert.Equal(InboxSignalKind.PersonalMention, signal.Kind);
        Assert.Equal("editor", signal.Actor);
    }

    [Theory]
    [InlineData("body")]
    [InlineData("comment")]
    [InlineData("review")]
    public async Task SelfEditedMentionDoesNotBecomeAPersonalRequest(string source)
    {
        var transport = EditedActorTransport(source, "another", "reviewer");
        var evidence = await Read(transport);
        Assert.Empty(evidence.Signals);
    }

    [Theory]
    [InlineData("body")]
    [InlineData("comment")]
    [InlineData("review")]
    public async Task OtherEditorsAreNotFilteredAsOriginalSelfAuthors(string source)
    {
        var evidence = await Read(EditedActorTransport(source, "reviewer", "editor"));
        var signal = Assert.Single(evidence.Signals);
        Assert.Equal(InboxSignalKind.PersonalMention, signal.Kind);
        Assert.Equal("editor", signal.Actor);
    }

    [Theory]
    [InlineData("reviewer")]
    [InlineData("other")]
    public async Task UnknownEditorProducesUncertaintyInsteadOfWrongSelfAttribution(string author)
    {
        var evidence = await Read(EditedActorTransport("body", author, null));
        Assert.False(evidence.IsComplete);
        Assert.Equal(InboxSignalKind.Uncertain, Assert.Single(evidence.Signals).Kind);
        Assert.Contains(evidence.ContextNotes, note => note.Contains("editor", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("reviewer", "editor", 1)]
    [InlineData("other", "reviewer", 0)]
    public async Task EditedReviewThreadCommentsUseVerifiedEditors(string originalAuthor, string editor, int personalMentions)
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath, InboxGitHubFixtures.Json(
            new[] { InboxGitHubFixtures.RestComment("edited-thread", author: originalAuthor, isEdit: true) }));
        var node = InboxGitHubFixtures.Comment("edited-thread", "@reviewer look at this", originalAuthor, edited: 3);
        node["editor"] = InboxGitHubFixtures.Actor(editor);
        transport.Enqueue("ReviewCommentEdits", InboxGitHubFixtures.ReviewCommentNodes(node));
        var evidence = await Read(transport);
        Assert.Equal(personalMentions, evidence.Signals.Count(signal => signal.Kind == InboxSignalKind.PersonalMention));
        Assert.Contains(transport.Requests, request => request.Query?.ToString() == "ReviewCommentEdits");
    }

    [Fact]
    public async Task SameSecondReviewCommentEditStillVerifiesEditor()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath,
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("same-second", edited: 1) }));
        var node = InboxGitHubFixtures.Comment("same-second", edited: 1);
        node["editor"] = InboxGitHubFixtures.Actor("reviewer");
        transport.Enqueue("ReviewCommentEdits", InboxGitHubFixtures.ReviewCommentNodes(node));
        Assert.Empty((await Read(transport)).Signals);
    }

    [Fact]
    public async Task ReviewCommentNodeReadsAreCompleteAndBoundedToOneHundredIds()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath,
            InboxGitHubFixtures.Json(Enumerable.Range(1, 100).Select(index => InboxGitHubFixtures.RestComment($"node-{index}")).ToArray(),
                new() { ["Link"] = $"<https://api.github.com{InboxGitHubFixtures.ReviewCommentPath}&page=2>; rel=\"next\"" }));
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath + "&page=2",
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("node-101") }));
        var evidence = await Read(transport);
        Assert.Equal(101, evidence.Signals.Count);
        var reads = transport.Requests.Where(request => request.Query?.ToString() == "ReviewCommentEdits").ToArray();
        Assert.Equal(2, reads.Length);
        Assert.Equal(100, Assert.IsType<string[]>(reads[0].Variables["ids"]).Length);
        Assert.Single(Assert.IsType<string[]>(reads[1].Variables["ids"]));
    }

    [Fact]
    public async Task ReviewCommentNodeLossIsNotAnEmptySuccessfulCollection()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath,
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("missing-node") }));
        transport.Enqueue("ReviewCommentEdits", InboxGitHubFixtures.ReviewCommentNodes());
        await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
    }

    [Fact]
    public async Task ReviewCommentPaginationAcceptsGitHubsRepositoryIdLinkForm()
    {
        // GitHub's REST pagination Link header sometimes rewrites "/repos/{owner}/{repo}/..."
        // as the equivalent "/repositories/{id}/..." form for the same resource; this is a
        // documented GitHub quirk, not a redirect to a different endpoint.
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath,
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("node-1") },
                new() { ["Link"] = "<https://api.github.com/repositories/555/pulls/42/comments?per_page=100&page=2>; rel=\"next\"" }));
        transport.Enqueue("/repositories/555/pulls/42/comments?per_page=100&page=2",
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("node-2") }));
        var evidence = await Read(transport);
        Assert.Equal(2, evidence.Signals.Count);
    }

    [Fact]
    public async Task ReviewCommentPaginationStillRejectsALinkToADifferentRepository()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath,
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("node-1") },
                new() { ["Link"] = "<https://api.github.com/repos/owner/other-repo/pulls/42/comments?per_page=100&page=2>; rel=\"next\"" }));
        await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
    }

    [Fact]
    public async Task ManyTeamMentionsInOneBodyShareOneStoredBodyNotOneCopyPerTarget()
    {
        // A single dependabot-style body can @-mention dozens of distinct team slugs; storing
        // the full body again for every mention target multiplies evidence size for zero gain.
        var teams = Enumerable.Range(1, 24).Select(index => $"owner/team-{index:D2}");
        var body = $"Bumps the typespec group: {string.Join(" ", teams.Select(team => "@" + team))}";
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject(body) };
        transport.Enqueue("/user/teams?per_page=100", new InboxGitHubResponse(404, "{}"));
        var evidence = await Read(transport);
        var mentionSignals = evidence.Signals.Where(s => s.Target.StartsWith("owner/team-", StringComparison.Ordinal)).ToList();
        Assert.Equal(24, mentionSignals.Count);
        Assert.All(mentionSignals, s => Assert.Equal(InboxSignalKind.Uncertain, s.Kind)); // none of these teams are verified
        Assert.Single(mentionSignals, s => s.Body == body);
        Assert.Equal(23, mentionSignals.Count(s => s.Body == ""));
    }

    [Fact]
    public async Task TeamMentionsRequirePaginatedVerifiedMembershipAndRemainLowerTier()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@OWNER/review-team please") };
        transport.Enqueue("/user/teams?per_page=100", InboxGitHubFixtures.Json(
            new[] { new { slug = "another", organization = new { login = "owner" } } },
            new() { ["Link"] = "<https://api.github.com/user/teams?per_page=100&page=2>; rel=\"next\"" }));
        transport.Enqueue("/user/teams?per_page=100&page=2", InboxGitHubFixtures.Json(
            new[] { new { slug = "review-team", organization = new { login = "owner" } } }));
        var evidence = await Read(transport);
        Assert.True(evidence.IsComplete);
        Assert.Equal(InboxSignalKind.TeamMention, Assert.Single(evidence.Signals).Kind);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task MissingTeamVisibilityRemainsExplicitUncertainty(int status)
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@owner/review-team please") };
        transport.Enqueue("/user/teams?per_page=100", new InboxGitHubResponse(status, "{}"));
        var evidence = await Read(transport);
        Assert.False(evidence.IsComplete);
        Assert.Equal(InboxSignalKind.Uncertain, Assert.Single(evidence.Signals).Kind);
        Assert.Contains(evidence.ContextNotes, note => note.Contains("Membership", StringComparison.Ordinal) ||
            note.Contains("membership", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Bumps @typespec/http-client-csharp to 1.0.0-alpha.20260917.5")]
    [InlineData("FYI @owner/other-team")]
    [InlineData("Updated `@azure-tools/typespec-autorest` in package.json")]
    public async Task MentionsOfTeamsTheUserIsNotInAreIgnoredWhenMembershipIsKnown(string body)
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject(body) };
        transport.Enqueue("/user/teams?per_page=100", InboxGitHubFixtures.Json(
            new[] { new { slug = "review-team", organization = new { login = "owner" } } }));
        var evidence = await Read(transport);
        Assert.Empty(evidence.Signals);
        Assert.True(evidence.IsComplete);
        Assert.Empty(evidence.ContextNotes);
    }

    [Fact]
    public async Task ReviewRequestsForTeamsTheUserIsNotInAreNotApplicable()
    {
        var other = InboxGitHubFixtures.TeamReviewer("other-team");
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline,
            [InboxGitHubFixtures.Event(reviewer: other)]));
        transport.Enqueue(InboxGitHubQuery.ReviewRequests, InboxGitHubFixtures.Page(InboxGitHubQuery.ReviewRequests,
            [InboxGitHubFixtures.Request(asCodeOwner: true, reviewer: other)]));
        transport.Enqueue("/user/teams?per_page=100", InboxGitHubFixtures.Json(
            new[] { new { slug = "review-team", organization = new { login = "owner" } } }));
        var evidence = await Read(transport);
        Assert.Empty(evidence.Signals);
        Assert.True(evidence.IsComplete);
    }

    [Fact]
    public async Task CopilotReviewBotRequestsDoNotMakeEvidenceIncomplete()
    {
        var bot = InboxGitHubFixtures.BotReviewer();
        var transport = RequestTransport(InboxGitHubFixtures.Review(), true);
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline,
            [InboxGitHubFixtures.Event(), InboxGitHubFixtures.Event("bot-request", reviewer: bot)]));
        transport.Enqueue(InboxGitHubQuery.ReviewRequests, InboxGitHubFixtures.Page(InboxGitHubQuery.ReviewRequests,
            [InboxGitHubFixtures.Request(asCodeOwner: true), InboxGitHubFixtures.Request("bot-current", reviewer: bot)]));
        var evidence = await Read(transport);
        Assert.True(evidence.IsComplete);
        Assert.Empty(evidence.ContextNotes);
        Assert.Equal(InboxSignalKind.ReReviewRequest, Assert.Single(evidence.Signals).Kind);
    }

    [Fact]
    public async Task TeamMembershipIncludesParentTeams()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@owner/parent-team please review") };
        transport.Enqueue("/user/teams?per_page=100", InboxGitHubFixtures.Json(new[]
        {
            new { slug = "child-team", organization = new { login = "owner" }, parent = new { slug = "parent-team" } }
        }));
        transport.Enqueue("/orgs/owner/teams/parent-team", InboxGitHubFixtures.Json(
            new { slug = "parent-team", organization = new { login = "owner" }, parent = (object?)null }));
        var evidence = await Read(transport);
        Assert.True(evidence.IsComplete);
        Assert.Equal(InboxSignalKind.TeamMention, Assert.Single(evidence.Signals).Kind);
    }

    [Fact]
    public async Task TeamMembershipIsReadOncePerClient()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@owner/review-team please") };
        transport.Enqueue("/user/teams?per_page=100", InboxGitHubFixtures.Json(
            new[] { new { slug = "review-team", organization = new { login = "owner" } } }));
        var client = new InboxGitHubClient(transport);
        await client.GetEvidenceAsync(InboxGitHubFixtures.Account, InboxGitHubFixtures.Notification(), CancellationToken.None);
        var second = await client.GetEvidenceAsync(InboxGitHubFixtures.Account, InboxGitHubFixtures.Notification(), CancellationToken.None);
        Assert.Equal(InboxSignalKind.TeamMention, Assert.Single(second.Signals).Kind);
        Assert.Single(transport.Requests, request => request.Path.StartsWith("/user/teams", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TeamRateLimitIsNotSwallowedAsMissingMembership()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@owner/review-team") };
        transport.Enqueue("/user/teams?per_page=100", new InboxGitHubResponse(403, "{\"message\":\"secondary rate limit\"}",
            new Dictionary<string, string> { ["Retry-After"] = "120" }));
        var error = await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
        Assert.True(error.IsRateLimit);
        Assert.NotNull(error.RetryAt);
    }

    [Fact]
    public async Task PartialOrganizationAccessIsVisibleEvenForAnAccessibleTeam()
    {
        var transport = new InboxGitHubFakeTransport { Subject = InboxGitHubFixtures.Subject("@owner/review-team") };
        transport.Enqueue("/user/teams?per_page=100", InboxGitHubFixtures.Json(
            new[] { new { slug = "review-team", organization = new { login = "owner" } } },
            new() { ["X-GitHub-SSO"] = "partial-results; organizations=99" }));
        var evidence = await Read(transport);
        Assert.False(evidence.IsComplete);
        Assert.Equal(InboxSignalKind.TeamMention, Assert.Single(evidence.Signals).Kind);
        Assert.Contains(evidence.ContextNotes, note => note.Contains("partial organization", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("COMMENTED")]
    [InlineData("APPROVED")]
    [InlineData("CHANGES_REQUESTED")]
    [InlineData("DISMISSED")]
    public async Task EveryEarlierSubmittedUserReviewStateCanEstablishReReview(string state)
    {
        var evidence = await Read(RequestTransport(InboxGitHubFixtures.Review(state: state)));
        var signal = Assert.Single(evidence.Signals);
        Assert.Equal(InboxSignalKind.ReReviewRequest, signal.Kind);
        Assert.True(signal.IsActive);
        Assert.Equal(InboxGitHubFixtures.Head, evidence.HeadSha);
        Assert.Equal(evidence.HeadSha, Assert.Single(evidence.Reviews).CommitSha);
    }

    [Theory]
    [InlineData("PENDING", "reviewer", "User", 2)]
    [InlineData("DRAFT", "reviewer", "User", 2)]
    [InlineData("COMMENTED", "someone-else", "User", 2)]
    [InlineData("COMMENTED", "reviewer", "Bot", 2)]
    [InlineData("COMMENTED", "reviewer", "User", 5)]
    [InlineData("COMMENTED", "reviewer", "User", 6)]
    public async Task DraftOtherBotOrNonEarlierReviewsDoNotEstablishReReview(string state, string author, string actorType, int submitted)
    {
        var evidence = await Read(RequestTransport(InboxGitHubFixtures.Review(state: state, author: author,
            actorType: actorType, submitted: submitted)));
        Assert.Equal(InboxSignalKind.ReviewRequest, Assert.Single(evidence.Signals).Kind);
        if (state is "PENDING" or "DRAFT")
            Assert.Empty(evidence.Reviews);
    }

    [Fact]
    public async Task OldPendingRequestAndNewHeadDoNotCreateReReview()
    {
        var transport = RequestTransport(InboxGitHubFixtures.Review(submitted: 8));
        transport.Subject["headRefOid"] = new string('a', 40);
        var evidence = await Read(transport);
        Assert.Equal(InboxSignalKind.ReviewRequest, Assert.Single(evidence.Signals).Kind);
        Assert.NotEqual(evidence.HeadSha, Assert.Single(evidence.Reviews).CommitSha);
    }

    [Fact]
    public async Task WithdrawnRequestIsInactiveEvenAfterAnEarlierReview()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Reviews, InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews, [InboxGitHubFixtures.Review()]));
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline,
            [InboxGitHubFixtures.Event(), InboxGitHubFixtures.Event("withdrawn", 6, removed: true)]));
        var evidence = await Read(transport);
        Assert.False(Assert.Single(evidence.Signals).IsActive);
        Assert.DoesNotContain(evidence.Signals, signal => signal.Kind == InboxSignalKind.ReReviewRequest && signal.IsActive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task CurrentOwnershipFlagOnlyAttachesToAttributableLatestRequest(bool? ownership)
    {
        var transport = RequestTransport(InboxGitHubFixtures.Review(), ownership);
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline,
            [InboxGitHubFixtures.Event("old", 1), InboxGitHubFixtures.Event("current", 5)]));
        var evidence = await Read(transport);
        var current = Assert.Single(evidence.Signals, signal => signal.IsActive);
        var historical = Assert.Single(evidence.Signals, signal => !signal.IsActive);
        Assert.Equal(ownership, current.AsCodeOwner);
        Assert.Null(historical.AsCodeOwner);
        if (ownership == null)
            Assert.False(evidence.IsComplete);
    }

    [Fact]
    public async Task CurrentRequestWithoutHistoryDoesNotInventReReviewChronology()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Reviews, InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews, [InboxGitHubFixtures.Review()]));
        transport.Enqueue(InboxGitHubQuery.ReviewRequests,
            InboxGitHubFixtures.Page(InboxGitHubQuery.ReviewRequests, [InboxGitHubFixtures.Request(asCodeOwner: true)]));
        var evidence = await Read(transport);
        Assert.Equal(InboxSignalKind.ReviewRequest, Assert.Single(evidence.Signals).Kind);
        Assert.True(evidence.Signals[0].AsCodeOwner);
        Assert.False(evidence.IsComplete);
        Assert.Contains(evidence.ContextNotes, note => note.Contains("lower bound", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurrentRequestContradictingWithdrawalIsNotVerifiedReReview()
    {
        var transport = RequestTransport(InboxGitHubFixtures.Review());
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline,
            [InboxGitHubFixtures.Event(), InboxGitHubFixtures.Event("withdrawn", 6, removed: true)]));
        var evidence = await Read(transport);
        Assert.False(evidence.IsComplete);
        Assert.Equal(InboxSignalKind.ReviewRequest, Assert.Single(evidence.Signals, signal => signal.IsActive).Kind);
    }

    [Fact]
    public async Task VerifiedTeamReRequestAfterUserReviewQualifies()
    {
        var team = InboxGitHubFixtures.TeamReviewer();
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Reviews, InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews, [InboxGitHubFixtures.Review()]));
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline,
            [InboxGitHubFixtures.Event(reviewer: team)]));
        transport.Enqueue(InboxGitHubQuery.ReviewRequests, InboxGitHubFixtures.Page(InboxGitHubQuery.ReviewRequests,
            [InboxGitHubFixtures.Request(asCodeOwner: true, reviewer: team)]));
        transport.Enqueue("/user/teams?per_page=100", InboxGitHubFixtures.Json(
            new[] { new { slug = "review-team", organization = new { login = "owner" } } }));
        var signal = Assert.Single((await Read(transport)).Signals);
        Assert.Equal(InboxSignalKind.ReReviewRequest, signal.Kind);
        Assert.Equal("owner/review-team", signal.Target);
        Assert.True(signal.AsCodeOwner);
    }

    [Fact]
    public async Task RefreshUsesTrackedSubjectWithoutNotificationsAndRetainsCapturedOwnership()
    {
        var before = await Read(RequestTransport(InboxGitHubFixtures.Review(), true));
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Reviews, InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews, [InboxGitHubFixtures.Review()]));
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline,
            [InboxGitHubFixtures.Event(), InboxGitHubFixtures.Event("removed", 6, removed: true)]));
        var refreshed = await new InboxGitHubClient(transport).RefreshEvidenceAsync(InboxGitHubFixtures.Account, before, CancellationToken.None);
        Assert.Equal(before.Id, refreshed.Id);
        Assert.True(Assert.Single(refreshed.Signals).AsCodeOwner);
        Assert.False(refreshed.Signals[0].IsActive);
        Assert.DoesNotContain(transport.Requests, request => request.Path.Contains("notifications", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PartialGraphQlDataIsRejected()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Subject, new InboxGitHubResponse(200,
            "{\"data\":{\"repository\":null},\"errors\":[{\"message\":\"Forbidden\"}]}"));
        var error = await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
        Assert.Contains("partial", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GraphQlRateErrorsExposeRetryGuidanceEvenWithHttp200()
    {
        var clock = new InboxGitHubClock();
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Subject, new InboxGitHubResponse(200,
            "{\"data\":null,\"errors\":[{\"type\":\"RATE_LIMITED\",\"message\":\"API rate limit exceeded\"}]}",
            new Dictionary<string, string>
            {
                ["X-RateLimit-Remaining"] = "0",
                ["X-RateLimit-Reset"] = clock.Now.AddMinutes(3).ToUnixTimeSeconds().ToString()
            }));
        var error = await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport, clock)
            .GetEvidenceAsync(InboxGitHubFixtures.Account, InboxGitHubFixtures.Notification(), CancellationToken.None));
        Assert.True(error.IsRateLimit);
        Assert.Equal(clock.Now.AddMinutes(3), error.RetryAt);
    }

    [Fact]
    public async Task GraphQlViewerMustMatchNotificationAccount()
    {
        var transport = new InboxGitHubFakeTransport { Account = InboxGitHubFixtures.Account with { Id = "99" } };
        await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
        Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData(nameof(InboxGitHubQuery.Comments))]
    [InlineData(nameof(InboxGitHubQuery.Reviews))]
    [InlineData(nameof(InboxGitHubQuery.Timeline))]
    [InlineData(nameof(InboxGitHubQuery.ReviewRequests))]
    public async Task AllGraphQlConnectionsRejectMissingContinuationCursor(string queryName)
    {
        var query = Enum.Parse<InboxGitHubQuery>(queryName);
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(query, InboxGitHubFixtures.Page(query, [], next: true, cursor: null));
        await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
    }

    [Fact]
    public async Task RepeatedCursorIsNotSilentlyTruncated()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Comments,
            InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [], true, "same"),
            InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [], true, "same"));
        await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
    }

    [Fact]
    public async Task FinalGraphQlPageCannotReuseItsIncomingCursor()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Comments,
            InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [InboxGitHubFixtures.Comment("first")], true, "same"),
            InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [InboxGitHubFixtures.Comment("second")], false, "same"));
        await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
    }

    [Fact]
    public async Task ExplicitPageBudgetFailsInsteadOfReturningPartialEvidence()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Comments,
            InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [InboxGitHubFixtures.Comment("first")], true, "next"));
        var error = await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport, maxPages: 1)
            .GetEvidenceAsync(InboxGitHubFixtures.Account, InboxGitHubFixtures.Notification(), CancellationToken.None));
        Assert.Contains("budget", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NullGraphQlConnectionNodeIsNotAnEmptySuccess()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Comments, InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [null]));
        await Assert.ThrowsAsync<InboxGitHubException>(() => Read(transport));
    }

    private static Task<InboxEvidence> Read(InboxGitHubFakeTransport transport) =>
        new InboxGitHubClient(transport).GetEvidenceAsync(InboxGitHubFixtures.Account, InboxGitHubFixtures.Notification(), CancellationToken.None);

    private static InboxGitHubFakeTransport RequestTransport(object review, bool? ownership = false)
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubQuery.Reviews, InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews, [review]));
        transport.Enqueue(InboxGitHubQuery.Timeline, InboxGitHubFixtures.Page(InboxGitHubQuery.Timeline, [InboxGitHubFixtures.Event()]));
        transport.Enqueue(InboxGitHubQuery.ReviewRequests,
            InboxGitHubFixtures.Page(InboxGitHubQuery.ReviewRequests, [InboxGitHubFixtures.Request(asCodeOwner: ownership)]));
        return transport;
    }

    private static InboxGitHubFakeTransport MentionTransport(string source, string body, int edited)
    {
        var transport = new InboxGitHubFakeTransport();
        switch (source)
        {
            case "body":
                transport.Subject["body"] = body;
                transport.Subject["lastEditedAt"] = InboxGitHubFixtures.Time(edited);
                break;
            case "comment":
                transport.Enqueue(InboxGitHubQuery.Comments, InboxGitHubFixtures.Page(InboxGitHubQuery.Comments,
                    [InboxGitHubFixtures.Comment("comment", body, edited: edited)]));
                break;
            case "review":
                transport.Enqueue(InboxGitHubQuery.Reviews, InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews,
                    [InboxGitHubFixtures.Review(author: "other", body: body, edited: edited)]));
                break;
            case "thread":
                transport.Enqueue(InboxGitHubFixtures.ReviewCommentPath,
                    InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.RestComment("thread", body, edited, isEdit: edited > 1) }));
                transport.Enqueue("ReviewCommentEdits",
                    InboxGitHubFixtures.ReviewCommentNodes(InboxGitHubFixtures.Comment("thread", body, edited: edited)));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(source));
        }
        return transport;
    }

    private static InboxGitHubFakeTransport EditedActorTransport(string source, string author, string? editor)
    {
        var transport = new InboxGitHubFakeTransport();
        var actor = editor == null ? null : InboxGitHubFixtures.Actor(editor);
        if (source == "body")
        {
            transport.Subject["body"] = "@reviewer edited request";
            transport.Subject["lastEditedAt"] = InboxGitHubFixtures.Time(5);
            transport.Subject["author"] = InboxGitHubFixtures.Actor(author);
            transport.Subject["editor"] = actor;
        }
        else if (source == "comment")
        {
            var comment = InboxGitHubFixtures.Comment("edited", author: author, edited: 5);
            comment["editor"] = actor;
            transport.Enqueue(InboxGitHubQuery.Comments, InboxGitHubFixtures.Page(InboxGitHubQuery.Comments, [comment]));
        }
        else
        {
            var review = InboxGitHubFixtures.Review(author: author, body: "@reviewer edited request", edited: 5);
            review["editor"] = actor;
            transport.Enqueue(InboxGitHubQuery.Reviews, InboxGitHubFixtures.Page(InboxGitHubQuery.Reviews, [review]));
        }
        return transport;
    }
}
