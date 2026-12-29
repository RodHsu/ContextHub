# Native broker launcher candidate

This source is a Windows-native bootstrap for the [fixed broker](../EnrollmentAuthority.md). It does not load a CLR, accept command-line options, read a password, open a database or change a Windows identity. It is not a service or a production enrollment tool.

The host owner must protect and pin the launcher and its directory before configuring any SSH command. The executable derives its directory from its own module path. It rejects nonlocal paths, reparse points, untrusted root ownership or write access, unexpected commands, the wrong actual SID and administrative tokens. The host owner must separately verify SSH authentication, effective account matching and absence of alternative login paths. A manifest hash or matching SID alone does not prove that SSH used the approved key.

## Protected manifest

`launcher.sha256` is UTF8 without a BOM, ends in a newline, and has this shape:

```text
ContextHub.BrokerLauncher.v1
SID <the actual enrolled broker SID>
<64 uppercase SHA256 characters>  runtime/pwsh.exe
<64 uppercase SHA256 characters>  Invoke-EnrollmentBroker.ps1
```

These sample lines are not a usable manifest. The actual file must include every file in the private execution tree except `launcher.sha256` itself, including the native executable, every runtime and driver file, broker entrypoint, module, SQL, profile, provider CA and source-registration files. Paths are relative with forward slashes. Duplicate case-insensitive paths, traversal, alternate streams and unregistered files are rejected. The manifest supports at most 4096 entries and 512 MiB of pinned file contents. Any credential blob included in the tree is only hashed after the native SID check; password decryption remains the managed broker's responsibility.

The root and manifest are owner-controlled, with SYSTEM or Administrators ownership. Other principals may only read or execute. Every execution directory, including the broker root, runtime and driver trees, is checked for ownership and unsafe writes. The launcher holds ancestor-directory and pinned-file read handles throughout the request. Code is hashed before managed startup and the complete tree inventory is checked before launch. Enrollment must bind this manifest, the native EXE hash and its native startup dependencies, the actual DLL search locations, and the existing broker profile to the same approved source/version. Native imports load before this program can inspect a manifest; their trust therefore requires host enrollment. This source does not approve a new manifest or silently update any host pin.

## Execution boundary

The input phase accepts one EOF-terminated UTF8 payload of 1 through 4096 bytes within five seconds. It does not interpret the payload as a command or choose a profile from it. The managed entrypoint performs the strict JSON validation.

The launcher creates a new Unicode environment from Windows APIs and fixed paths. It does not copy the parent environment. The allowlist is SystemRoot, windir, SystemDrive, COMSPEC, PATH, PSModulePath, USERPROFILE, APPDATA, LOCALAPPDATA, TEMP and TMP. Windows and user-profile paths come from the OS, not incoming environment values. The process uses a fixed absolute `runtime/pwsh.exe`, fixed working directory and `-NoLogo -NoProfile -NonInteractive -File Invoke-EnrollmentBroker.ps1`. No execution-policy override is used.

Only three stdio pipe endpoints are inherited through the handle allowlist. The job-list process attribute assigns the child to a new kill-on-close Job Object before its initial thread can run, avoiding a post-creation assignment gap. A 45-second budget starts immediately before calling CreateProcessW. Once that synchronous API returns, stdin writing, child waiting, output draining and response relay use only the remaining budget. An outer host watchdog remains necessary to enforce a hard cutoff if the OS process-creation call itself stalls. Each captured output stream has a 4096-byte bound. Writes use supervised cancellable worker threads rather than assuming a pipe's requested capacity prevents blocking. The upstream response also has a bounded write; a partial or blocked response is never followed by a second envelope. Failures terminate the child job before attempting a bounded `Unproven` response. Grandchildren in the job are terminated even if the first child exits while retaining output handles. Such a result never proves that a ticket was unused; the existing read-only Receipt path remains necessary.

The upstream native OS loader and enrolled directory remain trust boundaries. This code cannot repair a compromised SSH daemon, arbitrary same-SID execution, an untrusted native binary or a provider restore. Keep production activation blocked until actual host/token/profile, environment, pipe lifecycle, provider, drain and rollback evidence exists.

## Build and validation

Build only with a trusted x64 MSVC/Windows SDK developer environment:

```powershell
./tools/deployment/native/Build-BrokerLauncher.ps1 -OutputDirectory "$PWD/.agent/local/native-build"
```

The build runs level-four warnings as errors and native static analysis, records compiler/image versions, source HEAD, flags and artifact hashes, and produces an artifact inside the worktree's ignored local directory. No build output is installed automatically.

Windows CI smoke must use its actual runner SID, optionally under a restricted token of that same SID. It must not create an account, grant login rights or substitute a fake production identity. Test-only child scripts and placeholder broker files establish launcher behavior only; they do not establish broker, DPAPI or authority acceptance. No artifact from these tests authorizes production enrollment.

References: [CreateProcessW](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw), [process attribute lists](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute), [atomic job assignment](https://devblogs.microsoft.com/oldnewthing/20230209-00/?p=107812), [GitHub-hosted runner environments](https://docs.github.com/actions/reference/runners/github-hosted-runners).
