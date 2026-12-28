# Publish the packages

For the maintainer. The workflow [publish.yml](../../.github/workflows/publish.yml) runs all tests, packs the packages and, only if asked, publishes them on nuget.org. It never starts by itself.

A published version cannot be deleted or replaced, only unlisted. The open questions in the [concept](../explanation/concept.md#9-open-questions) should be settled before the first one.

## Set up once

The workflow uses [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): nuget.org issues a key for one hour, and no key is stored on GitHub.

1. Make the repository public. The packages link to it, and GitHub offers the environment of step 3 for private repositories only in paid plans. Right afterwards, turn on **Private vulnerability reporting** under **Settings > Security**: [SECURITY.md](../../SECURITY.md) sends people there, and GitHub offers it only for public repositories.
2. On nuget.org, open **Trusted Publishing** in the menu of your account and add a policy:

   | Field | Value |
   |---|---|
   | Policy owner | `Breukel-Software`, for which the prefix `AmHitz` is reserved |
   | Repository owner | `Breukel-Software-GmbH` |
   | Repository | `AmHitz` |
   | Workflow file | `publish.yml` |
   | Environment | `nuget` |

3. On GitHub, under **Settings > Environments**, create the environment `nuget` and allow only the branch `main`. Add yourself as a required reviewer. **Without a reviewer nothing waits**, and the packages are published before anyone has checked them.
4. On GitHub, under **Settings > Secrets and variables > Actions > Variables**, create `NUGET_USER` with the profile name on nuget.org of the person who created the policy, not the email address.

## Publish a version

1. Start **Publish packages** under **Actions** on `main` with the version, for example `0.1.0-preview.1`, and with **Publish**. After tests and packing, the run waits for your approval.
2. Check the packages in the artifact `packages` of this run. The summary of the run shows the commit and the checksums; the same values are in `manifest.json` in the artifact.
3. Approve the job **Publish on nuget.org**. It publishes exactly these packages, without building again. To discard them, reject the job.
4. Tag the commit from which the workflow ran:

   ```powershell
   git tag -a v0.1.0-preview.1 <commit> -m "AmHitz release 0.1.0-preview.1"
   git push origin v0.1.0-preview.1
   ```

Without **Publish**, the workflow only tests and packs. Another run builds new packages, so checking those says nothing about the ones that are published.

If publishing was interrupted, choose **Re-run failed jobs** in the same run. It uses the same packages and sends only the missing ones. If nuget.org refuses a package because it already exists, wait a few minutes until it is shown there, and try again. Do not start a new run with the same version: its packages come from another build and are refused.

`scripts/smoke/Test-Publishing.ps1` tests these rules with made-up packages.
