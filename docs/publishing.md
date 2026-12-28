# Publishing to nuget.org

GitHub Actions publishes the package using the file [publish.yml](../.github/workflows/publish.yml). No API key is stored: nuget.org issues a single-use one through [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing).

## First time

1. On [nuget.org/account/trustedpublishing](https://www.nuget.org/account/trustedpublishing) add a policy:
   - Repository Owner: `gandjustas`
   - Repository: `duplens`
   - Workflow File: `publish.yml`
   - Environment: `release`
2. In the repository settings create the `release` environment and add the `NUGET_USER` secret to it: the profile name on nuget.org, not the email. You can require manual approval of runs.

For a private repository the policy is valid for seven days and becomes permanent after the first publication.

## Every version

1. Raise `Version` in `Directory.Build.props`, describe the changes in `CHANGELOG.md` and in `PackageReleaseNotes`. Only the current version stays there.
2. Update `THIRD-PARTY-NOTICES.txt` if the dependencies changed.
3. Push the commit to `main`, wait for the check and create the tag `v<version>`.
4. On the Actions tab run `publish`, selecting this tag. A run from a branch or from another tag stops before publishing. It repeats the whole `ci` on both systems, including a check of the package on an example, and publishes the package that was checked.

To try a package on your machine:

```bash
dotnet pack src/DupLens.Cli -c Release -o artifacts/package
bash tests/Package/check.sh artifacts/package
```

A version number on nuget.org is taken forever: a published package can be hidden from search but cannot be replaced.
