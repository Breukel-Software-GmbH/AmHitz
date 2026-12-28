# Publish the packages

For the maintainer. The workflow [publish.yml](../../.github/workflows/publish.yml) runs all tests, packs the packages and, only if asked, publishes them on nuget.org. It never starts by itself.

A published version cannot be deleted or replaced, only unlisted. The open questions in the [concept](../explanation/concept.md#9-open-questions) should be settled before the first one.

## Set up once

The workflow uses [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): nuget.org issues a key for one hour, and no key is stored on GitHub.

1. Make the repository public. The packages link to it, and GitHub offers the environment of step 3 for private repositories only in paid plans.
2. On nuget.org, open **Trusted Publishing** in the menu of your account and add a policy:

   | Field | Value |
   |---|---|
   | Policy owner | `Breukel-Software`, for which the prefix `AmHitz` is reserved |
   | Repository owner | `Breukel-Software-GmbH` |
   | Repository | `AmHitz` |
   | Workflow file | `publish.yml` |
   | Environment | `nuget` |

3. On GitHub, under **Settings > Environments**, create the environment `nuget` and allow only the branch `main`. Add yourself as a required reviewer, so that every publication waits for your approval.
4. On GitHub, under **Settings > Secrets and variables > Actions > Variables**, create `NUGET_USER` with the profile name on nuget.org of the person who created the policy, not the email address.

## Publish a version

1. Start **Publish packages** under **Actions** with the version, for example `0.1.0-preview.1`, and without **Publish**. Check the packages in the artifact `packages`.
2. Start it again on `main` with the same version and with **Publish**.
3. Tag the commit from which the workflow ran:

   ```powershell
   git tag -a v0.1.0-preview.1 <commit> -m "AmHitz release 0.1.0-preview.1"
   git push origin v0.1.0-preview.1
   ```

If publishing was interrupted, run the failed job again. Packages that have already arrived are skipped.
