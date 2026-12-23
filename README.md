# ErrorSlip

Company documentation goes out of date because people change the code and forget to update the docs. ErrorSlip spots this for you.

**Example:** your setup guide says the app runs on port 5000. A developer changes it to 8080. ErrorSlip comments on their pull request:

> **Local setup** is now out of date. It says `localhost:5000`, but this change moves the app to `localhost:8080`.

Once the change is merged, it prepares the correction. Someone on the team approves it, and the page is updated.

It works with **Azure DevOps** and its wiki. GitHub and AWS are [planned](#future-development).

## Why it exists

A new developer joins a company, junior or senior, and opens the documentation to get set up. The steps fail, because the code moved on and nobody updated the page. They lose a day, ask around, and stop trusting the docs.

Nobody did anything wrong. Updating the docs is a separate job in a separate place, so it gets forgotten. ErrorSlip makes it part of every code change.

An *errata slip* is the note tucked into a printed book to list its mistakes.

## What it does

| When | Command | Result |
|---|---|---|
| A pull request is opened | `check --comment` | One comment listing the wiki pages the change would make wrong, with corrections |
| The change is merged | `check --plan`, then `apply` | Corrections are prepared, a person approves them, and only then is the wiki edited |
| On day one, then on a schedule | `scan` | A list of pages that are already out of date |

## How a check works

1. **Read** the code change, the whole wiki, and any Markdown in the repository.
2. **Filter** without AI. Tests, comments, formatting and private C# code are skipped unless the docs mention what changed. Every skip has a reason.
3. **Find the pages** without AI. At most 8 pages that mention something changed, or are closest to it, go further. The size of the wiki does not affect the AI cost.
4. **Ask Claude** about those pages only.
5. **Verify** in code. A finding is dropped unless its evidence is a real line of the code and the text to correct is on the page exactly once.
6. **Report**, or prepare a plan for approval.

An edit is refused if someone changed the page after ErrorSlip read it.

## Status

Early. Nothing below has been used by a real company yet.

| Part | State |
|---|---|
| Filter, page selection, verification, scan, plan and apply | Automated tests |
| Azure DevOps comments and wiki edits | Tested against a stub. **Not yet run on a live organisation** |
| Reading a live Azure wiki, the example pipeline, the Docker image | **Not yet run** |
| Claude on the Anthropic API and Microsoft Foundry | Compiles against the official SDKs. **Not yet run live** |
| Accuracy | **Not yet measured** |

## Try it without Azure

Needs the .NET 8 SDK and Git. `--docs` takes any folder of Markdown, including a wiki you have cloned.

```
dotnet run --project src/ErrorSlip -- scan --repo ../my-code --docs ../my-wiki
dotnet run --project src/ErrorSlip -- check --repo ../my-code --docs ../my-wiki --base main~1 --filter-only
```

Both are free and send nothing. To use Claude, sign in and drop `--filter-only`, or add `--ai` to `scan`:

```
ant auth login   # or set ANTHROPIC_API_KEY, ant CLI: https://platform.claude.com/docs/en/cli-sdks-libraries/cli/quickstart
```

Run with `--help` for every option.

## Use it in Azure

Copy [examples/azure-pipelines.yml](examples/azure-pipelines.yml) into a code repository. The setup steps are at the top of the file.

- `--wiki auto` uses the project's wiki. Use `--wiki "Other Project/Its Wiki"` when the docs live in another project; the pipeline then needs access to that project.
- Wikis published from a code repository are read and commented on, but not edited. Change those with a pull request.
- From your own machine, give `--org` and `--project`, and sign in with `az login` or set `AZURE_DEVOPS_PAT`.
- For a wiki that describes several repositories, give `scan` all of them: `--repo ../api,../web`. Otherwise everything in the missing ones looks out of date.

To keep the AI inside Azure, use Claude on Microsoft Foundry: `--provider foundry` with `ANTHROPIC_FOUNDRY_RESOURCE`. It signs in with Entra ID, or `ANTHROPIC_FOUNDRY_API_KEY`.

The default model is `claude-opus-5-6`, which needs 30-day data retention. On Foundry the default is `claude-opus-5-5`; use that too under zero data retention. If a safety check declines a request, it is retried on another Claude model.

## Privacy and cost

- `.env` files, keys, certificates and Terraform state are never sent. Add more with `--exclude` or `.errorslip.json`.
- Likely secrets are replaced with `[REDACTED]` before sending, in code and in pages. This is pattern matching and will not catch everything.
- `.errorslip.json` is read from the merged code, so a pull request cannot loosen it: `{ "exclude": ["internal/**"], "maxCost": 0.5 }`
- Each run logs the files and pages sent, the token counts and the estimated cost, without contents. In a pipeline, publish the log or it is lost with the agent.
- A run stops before it could pass `--max-cost` (default $1).
- If the AI call fails, `check` warns and exits 0, so it never blocks a pull request.

## Measuring it

```
dotnet run --project src/ErrorSlip -- eval --cases eval --filter-only   # free
dotnet run --project src/ErrorSlip -- eval --cases eval                 # calls the model
```

`eval/synthetic.json` holds 32 small cases written by hand. They check that the pieces behave. They do **not** show how accurate ErrorSlip is on real documentation.

## Limits

- Public API detection is for C#. Other languages rely on what the docs mention and on configuration files.
- `scan` finds things the docs mention that no longer exist in the code. It cannot find a page that is wrong in some other way, or a subject nobody documented.
- A change that affects a page without sharing any words with it can be missed.
- Images and diagrams are not read.

## Future development

Azure comes first, so that one platform works properly before the next is added. Planned, not built:

**GitHub**
- Comments on GitHub pull requests, and a GitHub Action
- GitHub Wiki as a documentation source

**AWS**
- CodeCommit pull requests, and running in CodeBuild
- Claude on Amazon Bedrock, signed in with IAM roles

**Documentation kept elsewhere**
- SharePoint and Confluence

Each platform implements one small interface, `IPlatform`; the checking itself does not change.

Built with Claude Code.
