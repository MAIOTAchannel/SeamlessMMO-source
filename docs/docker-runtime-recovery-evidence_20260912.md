# Docker runtime recovery evidence

On 2026-09-12, the resumed Gateway full run lost access to Docker's Linux engine. Docker Desktop processes were absent and the `dockerDesktopLinuxEngine` pipe did not exist. Starting the installed Desktop did not initially restore the engine: its backend reported that it could not remove the existing `dockerInference` Unix socket while initializing the Inference manager. After isolating that runtime directory, startup exposed the same failure for the Secrets Engine's `engine.sock`.

The local errors match reports in Docker's own issue tracker: [Inference runtime endpoint startup failure](https://github.com/docker/desktop-feedback/issues/625) and [sequential Inference/Secrets Engine socket failures](https://github.com/docker/desktop-feedback/issues/531). These reports support the diagnosis of this startup failure; they do not establish the cause of the earlier Docker Desktop/testhost hang or explain why Desktop had stopped.

## Recovery performed

Only Desktop/backend processes launched during the recovery were stopped, after checking their executable paths and creation times. Ubuntu and other WSL environments were not shut down. The exact socket rename failed with an IOException, so the containing runtime directories were renamed instead. Before each directory rename, absolute source/target boundaries, absence of a destination collision, non-reparse directory attributes, and an exact socket-only contents list were checked.

The preserved directories are:

- `C:/Users/h2005/AppData/Local/Docker/run.codex-stale-20260912-212302`
- `C:/Users/h2005/AppData/Local/Docker/run.codex-stale-20260912-212546`
- `C:/Users/h2005/AppData/Local/docker-secrets-engine.codex-stale-20260912-212546`

The first directory contained only `dockerEthernetVfkit`, `dockerInference`, and `userAnalyticsOtlpHttp.sock`; the Secrets Engine directory contained only `engine.sock`. Fresh runtime directories were created and Desktop was launched hidden from its existing user-local installation. No database, image, volume, credential contents, Docker settings, or WSL distribution data was deleted or reset. Raw backend logs were not copied into the repository.

## Verification and limits

- `docker version --format '{{.Server.Version}}'`: exit 0, server `29.6.2`.
- `docker info --format '{{.OSType}} / {{.ServerErrors}}'`: exit 0, `linux / []`.
- A disposable `redis:7-alpine` container ran `redis-server --version` with `--rm --pull never --network none`: exit 0, Redis `7.4.11`. No volume or external network was attached.
- Read-only CLI probes were bounded and their owned processes stopped when startup was unresponsive. No probe remained running after recovery.

This proves engine and container execution recovery. The failed Gateway full run remains a failed environment-dependent run. Its changed actual-host cases and final Gateway regression suite must run again against the recovered engine; prior passes do not replace those checks.
