using System.Text;
using Amazon.CodeCommit;
using Amazon.CodeCommit.Model;
using ErrorSlip.Core;

namespace ErrorSlip.Hosts;

/// <summary>AWS CodeCommit, signed in through the normal AWS credential chain.</summary>
internal sealed class CodeCommitHost(IAmazonCodeCommit client, string repository) : IPullRequestHost
{
    public async Task UpsertCommentAsync(string prId, string markdown, bool createIfMissing, CancellationToken ct)
    {
        // CodeCommit limits a comment to 10,240 characters.
        var content = markdown.Length > 10_000 ? markdown[..10_000] + "\n...(truncated)" : markdown;
        var pr = (await client.GetPullRequestAsync(new GetPullRequestRequest { PullRequestId = prId }, ct)).PullRequest;
        var target = pr.PullRequestTargets.First(t => t.RepositoryName == repository);

        string? token = null;
        do
        {
            var page = await client.GetCommentsForPullRequestAsync(
                new GetCommentsForPullRequestRequest { PullRequestId = prId, NextToken = token }, ct);
            var mine = (page.CommentsForPullRequestData ?? [])
                .SelectMany(d => d.Comments ?? [])
                .FirstOrDefault(c => c.Deleted != true && c.Content?.StartsWith(Report.Marker, StringComparison.Ordinal) == true);
            if (mine is not null)
            {
                await client.UpdateCommentAsync(new UpdateCommentRequest { CommentId = mine.CommentId, Content = content }, ct);
                return;
            }
            token = page.NextToken;
        } while (!string.IsNullOrEmpty(token));

        if (!createIfMissing) return;
        await client.PostCommentForPullRequestAsync(new PostCommentForPullRequestRequest
        {
            PullRequestId = prId,
            RepositoryName = repository,
            BeforeCommitId = target.DestinationCommit,
            AfterCommitId = target.SourceCommit,
            Content = content,
        }, ct);
    }

    public async Task<OpenFixPr?> FindFixPrAsync(string targetBranch, CancellationToken ct)
    {
        string? token = null;
        do
        {
            var page = await client.ListPullRequestsAsync(new ListPullRequestsRequest
            {
                RepositoryName = repository, PullRequestStatus = PullRequestStatusEnum.OPEN, NextToken = token,
            }, ct);
            foreach (var id in page.PullRequestIds ?? [])
            {
                var pr = (await client.GetPullRequestAsync(new GetPullRequestRequest { PullRequestId = id }, ct)).PullRequest;
                if (pr.PullRequestTargets.Any(t => t.SourceReference == $"refs/heads/{HostNames.FixBranch}"
                                                   && t.DestinationReference == $"refs/heads/{targetBranch}"))
                    return new OpenFixPr(id, pr.Description ?? "");
            }
            token = page.NextToken;
        } while (!string.IsNullOrEmpty(token));
        return null;
    }

    public async Task<string> UpsertFixPrAsync(FixPr fix, OpenFixPr? existing, CancellationToken ct)
    {
        // CodeCommit cannot move a branch, so an open pull request gets another commit on the same branch.
        var parent = fix.HeadCommit;
        if (existing is null)
        {
            try { await client.DeleteBranchAsync(new DeleteBranchRequest { RepositoryName = repository, BranchName = HostNames.FixBranch }, ct); }
            catch (BranchDoesNotExistException) { }
            await client.CreateBranchAsync(new CreateBranchRequest
            {
                RepositoryName = repository, BranchName = HostNames.FixBranch, CommitId = fix.HeadCommit,
            }, ct);
        }
        else
        {
            var branch = await client.GetBranchAsync(new GetBranchRequest { RepositoryName = repository, BranchName = HostNames.FixBranch }, ct);
            parent = branch.Branch.CommitId;
        }

        try
        {
            await client.PutFileAsync(new PutFileRequest
            {
                RepositoryName = repository,
                BranchName = HostNames.FixBranch,
                FilePath = fix.Path,
                FileContent = new MemoryStream(Encoding.UTF8.GetBytes(fix.Content)),
                ParentCommitId = parent,
                CommitMessage = fix.Title,
            }, ct);
        }
        catch (SameFileContentException) { }

        var description = fix.Body.Length > 10_000 ? fix.Body[..10_000] : fix.Body;
        if (existing is not null)
        {
            await client.UpdatePullRequestDescriptionAsync(
                new UpdatePullRequestDescriptionRequest { PullRequestId = existing.Id, Description = description }, ct);
            return existing.Id;
        }
        var created = await client.CreatePullRequestAsync(new CreatePullRequestRequest
        {
            Title = fix.Title.Length > 150 ? fix.Title[..150] : fix.Title,
            Description = description,
            Targets = [new Target { RepositoryName = repository, SourceReference = HostNames.FixBranch, DestinationReference = fix.TargetBranch }],
        }, ct);
        return created.PullRequest.PullRequestId;
    }
}
