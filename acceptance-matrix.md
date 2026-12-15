# BeamDesk Acceptance Matrix

BeamDesk is an **attended-only** product. This matrix differentiates automated verification from real-device checks that cannot be truthfully completed from a headless Linux build environment.

| Capability | Automated evidence | Current status | Required real-device acceptance check |
|---|---|---|---|
| One-time support-code lifecycle | Portal regression suite: creation, join, expiry, terminal cleanup | Passing | Create and join a disposable session from two separate browsers. |
| Separate view and control approval | Portal and Linux permission-state tests | Passing | Host approves view, denies control, then approves control on a real desktop. |
| Browser signaling/input boundary | Portal tests: consent gate, role checks, canonical input validation, terminal rejection | Passing | Validate an offer/answer/ICE exchange between two real devices. |
| Audit, report-and-end, and retention | Portal tests: protected terminal audit, abuse-report termination, and bounded memory purge | Passing | Verify audit visibility for both session roles after an intentional end, then confirm the documented retention policy matches the production deployment. |
| Abuse and network limits | Portal tests: active-session cap and retry metadata | Passing | Confirm trusted-proxy configuration with the production hosting provider. |
| TURN credential issue path | Portal and Linux tests: consent gate, credential expiry equal to session expiry, missing-secret failure. Relay-only E2E through a local use-auth-secret relay (`scripts/turn-dev-server`): operator relay ↔ host relay, video plus 300 s soak, control, pause and end | Passing locally; production CoTURN not yet deployed | Deploy CoTURN with the protected shared secret and repeat the relay-only run between two separate networks. |
| Linux Wayland view/control | Rust tests: portal approval gates and PipeWire/WebRTC graph construction | Build verified | Test GNOME and KDE Wayland compositor dialogs, PipeWire stream, and RemoteDesktop/EIS control. |
| Linux X11 view/control | Rust tests: capability selection, inaccessible-display failure, X11 media graph, strict XTEST mapping | Build verified | Run inside a logged-in Xorg session with the inherited `DISPLAY` and validate view, control revoke, and pressed-key cleanup. |
| Windows 10/11 view/control | xUnit (33): input gating, replay, held-key release, pointer clamping, key allow-list, SSE, real Graphics Capture + VP8 encode. UI-Automation E2E (`windows-host-agent/e2e`): join → approve view → live 1920×1080 video in Chrome → approve control → pointer lands at display centre → pause blocks input → end | Passing on Windows 10 22H2 (single display, direct connectivity) | Repeat on Windows 11, on a multi-monitor/mixed-DPI desktop, across two separate networks with TURN relay, and confirm a UAC prompt refuses remote input. |

## Current test commands

```bash
cd /home/ubuntu/remote-support-portal && pnpm test
cd /home/ubuntu/remote-support-portal/linux-host-agent && cargo test
# In a second terminal after starting the portal, or against a deployed URL:
cd /home/ubuntu/remote-support-portal && BEAMDESK_SMOKE_URL="https://your-beamdesk-portal.example/" pnpm smoke
```

The current automated suite intentionally exercises protocol, authorization, lifecycle, and native graph construction. It does not represent a claim of end-to-end remote desktop access until the indicated Wayland, X11, Windows, and TURN tests are run on real devices.
