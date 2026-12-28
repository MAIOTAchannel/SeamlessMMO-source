# Private runtime normal-stop focused verification

Build/run on MAIN Windows using a new evidence directory. No PostgreSQL, Redis, notebook, production backend or Unity process is used.

```powershell
dotnet build tools/startertown-stage5/runtime-control-tests/RuntimeControlTests.csproj -c Release -o <new-tests-bin>
dotnet <new-tests-bin>/RuntimeControlTests.dll
```

The executable verifies optional-disabled/partial-invalid configuration, wrong protocol/command/control ID/PID/start/token/type, malformed JSON, oversized input, incomplete-input deadline, case-sensitive properties and one authenticated callback. Two owned child processes exercise the actual shared control with ASP.NET `app.Lifetime.StopApplication` and a Gateway-style stop-flag loop, respectively, requiring normal cleanup and exit0. A test failure prints only completed check names; tokens are never output. A hung owned child is terminated only by the test's cleanup fallback and does not pass graceful-exit checks.

Production control is disabled when all three environment variables are absent. Windows-only opt-in variables: `SEAMLESS_RUNTIME_CONTROL_PIPE`, `SEAMLESS_RUNTIME_CONTROL_TOKEN`, `SEAMLESS_RUNTIME_CONTROL_ID`. Pipe/control ID are 1–128 ASCII letters, digits, dot, underscore or hyphen; token is 32–256 UTF-8 bytes. The pipe is `CurrentUserOnly`. Configure only owned child-process environments; token must never appear in argv or evidence.

Wire is one newline-delimited UTF-8 JSON request, at most4096 bytes including newline, completed within5 seconds after connection. All properties are exact case-sensitive camelCase, with no duplicate or extra properties:

```text
protocolVersion: 1
command: "Stop"
controlId: exact configured ID
processId: exact own PID
processStartUtc: Process.StartTime.ToUniversalTime().ToString("O", InvariantCulture), UTC seven digits and terminal Z
token: exact protected configured token
```

Reply properties are `accepted`, `saveConfirmed` (alwaysfalse), `processId`, `controlId`. No token echo. Authentication uses constant-time token byte comparison. After accepted reply flush, the callback requests normal application stop; acceptance alone is not process exit or saved gameplay data. The launcher must check exact owned PID/start exit and retain uncertainty on timeout. Durable persistence requires separate readback evidence. ASP host and loop fixtures prove the shared shutdown contract, not real backend DB flush, reboot/service behavior or notebook deployment.
