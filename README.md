# AI Usage Service

**AI Usage Service** is a standalone background collector for Codex and Claude subscription limits. It manages profiles, records quota history, and publishes readings through a versioned local REST API. It runs under the user's account and delegates sign-in to the vendor CLIs.

[Codex Usage Dock](https://github.com/vmgoshko/AIUsageDock) is a separate Command Palette extension that displays readings and manages profiles. Kindle Dashboard reads the same API to show quota sensors on Kindle. Other applications can use the [OpenAPI contract](Host/openapi.json) and their HTTP client of choice.

## Install on Windows

Build the self-contained Windows release with `powershell -ExecutionPolicy Bypass -File .\Build-AIUsageService.ps1`. The archive is `bin\AIUsageService-win-x64.zip`. Extract it and run `Install-AIUsageService.ps1` as the Windows user who will sign in. The scheduled task starts the collector at sign-in. Install the vendor CLIs you intend to use.

Run the commands below from PowerShell as the same user.

```powershell
$usageApp = Join-Path $env:LOCALAPPDATA 'Programs\AIUsageService\AIUsageService.exe'
& $usageApp profile add codex --name Personal
& $usageApp profile add claude --name Work
& $usageApp status
& $usageApp access create --name TestClient --scope read
```

Use the returned URL and bearer token for HTTP requests. The API listens on IPv4 loopback by default. The schema is shipped as `openapi.json` and served at `/openapi.json` with a valid token. To rotate a token, create it again with the same name. The previous token stops working.

```powershell
curl.exe -fsS -H "Authorization: Bearer $usageToken" http://127.0.0.1:8770/v1/usage
```

Without HTTP, install with `-NoHttp` or run `AIUsageService serve --no-http`. The owner can still use `AIUsageService status`, `AIUsageService usage`, and the same setup commands. The graphical clients described below use REST.

## Command Palette

On an existing Dock installation, close Command Palette before running the installer with `-ImportDock`. The service imports the Dock catalog and history and reuses the existing vendor CLI profile directories. On a clean machine, start with an empty catalog. Creating profiles from Command Palette requires a management token, obtained with `AIUsageService access create --name CommandPalette --scope manage`.

Save the returned `url` and `token` in `%USERPROFILE%\.codex-usage-dock\service.json`. The settings file is private to the Windows user. Then launch the updated CodexUsageDock extension. Existing Dock band IDs are preserved by keeping the mapping to its catalog. The updated extension can also run with its original local providers when no service configuration is present.

## Kindle Dashboard

Create a read token with `AIUsageService access create --name KindleDashboard`. Configure `AIUsage:Url` and `AIUsage:Token` for the Windows Kindle Dashboard process through its protected configuration. For a one-off console run, use the `AIUsage__Url` and `AIUsage__Token` environment variables. For the installed service, set those variables in its service configuration with administrator access. Restart Kindle Dashboard after configuring it. The editor lists the new sensors under `AI`, and the Kindle gets the resulting tiles through its existing frame endpoint.

## REST behavior

`GET /v1/profiles` returns all configured profiles, including profiles still waiting for sign-in or data. `GET /v1/usage` returns the last snapshot. `GET /v1/profiles/{id}/history` returns up to 14 days of successful samples. Profile IDs and limit IDs are stable across renaming. Timestamps are UTC and `usedPercent` is the percentage consumed.

`POST /v1/profiles` accepts `provider` and `name`. `POST /v1/profiles/{id}/login` queues interactive CLI sign-in in the current Windows session. Poll `GET /v1/profiles/{id}` for progress. `PATCH /v1/profiles/{id}`, `POST /v1/profiles/{id}/refresh` and `DELETE /v1/profiles/{id}` require a management token.


## Build from source

Run `dotnet build AIUsageService.slnx` from the repository root with the .NET 10 SDK.

## Project origins and licenses

The collector adapts provider code developed in [Codex Usage Dock](https://github.com/vmgoshko/AIUsageDock), which was based on [GChavez0210/AIUsageDock](https://github.com/GChavez0210/AIUsageDock). The service, its profile management, and its REST API are developed in this repository.

The Windows archive includes the [upstream MIT license](Core/LICENSE), [third-party notices](Core/THIRD_PARTY_NOTICES.md), and [additional license texts](Core/LICENSES/).
