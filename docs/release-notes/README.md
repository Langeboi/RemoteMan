# Release notes

One file per stable release, named after the version: `0.2.1.md`, `0.3.0.md`. The release workflow uses it as the
text of the GitHub release (and of the update), so write it for people who use RemoteMan.

To release, open a pull request into main that bumps `<Version>` in `src/RemoteMan.App/RemoteMan.App.csproj` and
adds `docs/release-notes/<version>.md`. Merging it tags the merge commit `v<version>`, builds the installer and
publishes the release. The pull request check fails if the notes file is missing.

To retry a failed release, run Actions > release > Run workflow on main.
