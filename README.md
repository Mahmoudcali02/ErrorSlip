# ErrorSlip

ErrorSlip finds the parts of a README that a code change has made **wrong** or **incomplete**, and shows the line of the diff that proves it. It never writes to your main branch: it comments on the pull request, or opens a fix pull request for a person to review.

## Status

Early. Please read this before relying on it.

| Part | State |
|---|---|
| Core, filter, verification, CLI | Covered by automated tests (see the CI results) |
| GitHub | Request handling tested against a stub. Not yet run on a live pull request |
| Azure DevOps | Partly tested against a stub. Not yet run live |
| AWS CodeCommit | Compiles. Not tested |
| Claude on the Anthropic API, Bedrock, Foundry | Compiles against the official SDKs. Not yet run live |
| Docker image | Not yet built |
| Accuracy | Not yet measured with the model |

## How it works

1. **Diff** the change with `git diff`.
2. **Extract facts** from the README without AI: commands, environment variables, ports, paths, options and routes.
3. **Filter** without AI. Tests, docs, CI files, comments, formatting and private C# code are skipped unless they touch a README fact. Every skip has a reason.
4. **Ask Claude** about what is left, with a fixed JSON schema for the answer.
5. **Verify** in code. A finding is dropped unless its evidence line is really in the diff and, for a fix, its README text appears exactly once.
6. **Report** as one pull request comment, or one open fix pull request.

## Try it

Needs the .NET 8 SDK and Git.

```
ant auth login   # or set ANTHROPIC_API_KEY, ant CLI: https://platform.claude.com/docs/en/cli-sdks-libraries/cli/quickstart
dotnet run --project src/ErrorSlip -- check --repo <your repo> --base main --head my-branch
```

The default mode is `dry-run`, which only prints. Add `--filter-only` to see what would be sent without calling the AI or spending anything. Run with `--help` for every option.

## Use it in CI

| Platform | Example |
|---|---|
| GitHub Actions | [examples/github-workflow.yml](examples/github-workflow.yml) |
| Azure Pipelines | [examples/azure-pipelines.yml](examples/azure-pipelines.yml) |
| AWS CodeBuild | [examples/codecommit-buildspec.yml](examples/codecommit-buildspec.yml) |

On GitHub, pull requests from forks get no secrets, so the check warns and passes. `fix-pr` covers those changes after they merge. Pull requests opened with the default `GITHUB_TOKEN` do not start other workflows, so required checks on the fix pull request may need a different token.

## Choosing where Claude runs

| `--provider` | Sign in | Settings |
|---|---|---|
| `anthropic` (default) | `ant auth login`, or `ANTHROPIC_API_KEY` | |
| `bedrock` | IAM role or AWS profile | `AWS_REGION` |
| `foundry` | Entra ID, or `ANTHROPIC_FOUNDRY_API_KEY` | `ANTHROPIC_FOUNDRY_RESOURCE` |

The default model is `claude-opus-5-6`. It needs 30-day data retention; under zero data retention, or on a Foundry deployment hosted on Azure, use `--model claude-opus-5-5`. If a safety check declines a request, Anthropic's fallback setting retries it on another model, which is switched on.

## Privacy and cost

- `.env` files, keys, certificates and Terraform state are never sent. Add more with `--exclude` or `.errorslip.json`.
- Likely secrets are replaced with `[REDACTED]` before sending. This is pattern matching and will not catch everything.
- `.errorslip.json` is read from the base commit, so a pull request cannot loosen it: `{ "exclude": ["internal/**"], "maxCost": 0.5 }`
- Each run logs which files were sent, the token counts and the estimated cost, but no file contents. In CI, save the log as an artifact or it is lost with the runner.
- A run that could cost more than `--max-cost` (default $1) is refused. Estimates use Anthropic's rates; Bedrock bills at AWS rates.
- If the AI call fails, ErrorSlip warns and exits 0, so it never blocks a pull request.

## Measuring it

```
dotnet run --project src/ErrorSlip -- eval --cases eval --filter-only   # free
dotnet run --project src/ErrorSlip -- eval --cases eval                 # calls the model
```

`eval/synthetic.json` holds 32 small cases written by hand. They check that the pieces behave; they do **not** show how accurate ErrorSlip is on real projects. That needs labelled commits from real repositories, which is the next piece of work.

## Limits

- Only the root `README.md` (or one file given with `--readme`).
- Public API detection is for C#. Other languages rely on README facts and configuration files.
- A change that makes the README wrong without touching anything recognisable can be filtered out.

Built with Claude Code.
