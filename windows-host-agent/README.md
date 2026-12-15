# BeamDesk Windows Host Agent

This WPF app is the attended-support host for Windows 10 (version 1903 or later) and Windows 11. The person at the PC enters a support code, then approves screen viewing and remote control separately. They can pause control or end the session at any time.

## What it does

| Step | Behavior |
|---|---|
| Join | Enter the support code. Joining shares nothing. |
| View request | A local panel asks which display to share. Nothing is captured until **Approve screen view** is clicked. Windows draws its own yellow capture border around the shared display for as long as it is shared. |
| Streaming | Windows Graphics Capture → VP8 (libvpx) → WebRTC with DTLS-SRTP, using SIPSorcery. The browser operator sends the offer and the host only answers. Short-lived TURN credentials from the portal are used when the deployment has them; otherwise the connection is direct-only. |
| Control request | A separate panel asks for keyboard and mouse control. Input is applied with `SendInput` only while the portal *and* the local app both show `CONTROL_ACTIVE`. |
| Pause / end | Pausing control stops input locally before the network round-trip. Every held key and mouse button is released. Ending the session, or any state other than `CONTROL_ACTIVE`, does the same, and losing view approval stops capture and the stream. |

## Safety boundaries

- **Display selection, not the system picker.** The person chooses a whole display in BeamDesk's own approval panel, and capture uses `CreateForMonitor`. The Windows picker can return a window, and its result doesn't say which monitor was chosen, so pointer input couldn't be confined to what the operator sees. Windows still shows its capture border, so sharing stays visible outside BeamDesk.
- **Pointer confinement.** Normalized pointer positions are clamped to the shared display, so the operator can't reach another monitor.
- **Key allow-list.** Only allow-listed `KeyboardEvent.code` values are injected, using scan codes. The Windows logo keys are refused. Ctrl+Alt+Del and the secure desktop can't be reached by `SendInput`.
- **No elevation.** The app runs `asInvoker` with no `uiAccess`. Windows UIPI therefore blocks input to elevated windows (for example a UAC prompt), and the host reports the refusal.
- **Replay protection.** Input batches with a stale or replayed sequence number are dropped.
- **HTTPS only.** The portal URL must be HTTPS. Plain HTTP is accepted only for a loopback address during development.
- **Fail closed.** If capture or the encoder can't start before approval, the request stays pending. If media setup fails after the portal recorded the approval, the session is ended. The app has no unattended mode, service, or persisted credentials.

## Build, test and run

Requires the .NET 8 SDK on x64 Windows.

```powershell
dotnet build .\BeamDesk.HostAgent\BeamDesk.HostAgent.csproj -c Release
dotnet test  .\BeamDesk.HostAgent.Tests\BeamDesk.HostAgent.Tests.csproj -c Release
$env:BEAMDESK_PORTAL_URL = "https://your-portal.example/"
dotnet run --project .\BeamDesk.HostAgent\BeamDesk.HostAgent.csproj -c Release
```

The unit tests cover input gating, sequence replay, held-key release, pointer clamping across monitors, the key allow-list, the SSE parser, the portal URL rule and the compatibility preflight. Two tests marked `Category=Desktop` capture a real frame and VP8-encode it. They need an interactive desktop, so CI skips them with `--filter "Category!=Desktop"`.

Set `BEAMDESK_HOST_LOG` to a file path to record connection steps. Add `BEAMDESK_HOST_LOG_VERBOSE=1` for SIPSorcery's ICE/DTLS detail. Tokens, SDP and input contents are never logged. `BEAMDESK_ICE_RELAY_ONLY=1` forces relay-only ICE for TURN acceptance runs (see [scripts/turn-dev-server](../scripts/turn-dev-server/README.md)).

## End-to-end acceptance run

[`e2e/`](e2e/) drives the real app through UI Automation, with headless Chrome as the operator. It covers joining, view approval, live video arriving in the browser, control approval, the remote pointer landing at the display centre, pause blocking further input, and ending the session.

```powershell
pnpm start                       # in the repository root, portal on 127.0.0.1:4173
cd windows-host-agent\e2e; npm install
node e2e.mjs ..\BeamDesk.HostAgent\bin\Release\net8.0-windows10.0.19041.0\win-x64\BeamDesk.HostAgent.exe
```

This run moves the real mouse pointer of the PC, so don't touch the mouse while it runs. `BEAMDESK_E2E_SOAK_SECONDS` adds a stream-stability phase and `BEAMDESK_E2E_RELAY_ONLY=1` forces the browser onto TURN. Set `BEAMDESK_E2E_BROWSER` if Chrome is not in its default location.

The agent must be code-signed before public distribution.
