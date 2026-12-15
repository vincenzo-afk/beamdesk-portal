# BeamDesk development TURN relay

A small [pion/turn](https://github.com/pion/turn) relay for local acceptance runs. It validates the same time-limited HMAC-SHA1 credentials as CoTURN's `use-auth-secret` mode, so the portal's real credential path is exercised. **Not for production.** Deploy CoTURN for that (see [turn-reliability-notes.md](../../turn-reliability-notes.md)).

```powershell
cd scripts/turn-dev-server
go build -o beamdesk-turn.exe .
$env:BEAMDESK_TURN_SHARED_SECRET = "<random secret>"
.\beamdesk-turn.exe -public-ip <this machine's LAN IP>

# portal, in another shell, with the same secret:
$env:BEAMDESK_TURN_URLS = "turn:<LAN IP>:3478?transport=udp"
pnpm start
```

To prove the relay path, force both peers to relay-only during the Windows end-to-end run:

```powershell
$env:BEAMDESK_E2E_RELAY_ONLY = "1"   # browser operator
$env:BEAMDESK_ICE_RELAY_ONLY = "1"   # Windows host
node windows-host-agent/e2e/e2e.mjs <path-to-BeamDesk.HostAgent.exe>
```

The run reports the selected ICE pair (for example `operator relay <-> host relay`) and fails if a relay-only run used anything else. Set `BEAMDESK_E2E_SOAK_SECONDS` to check that the stream keeps delivering video over time.
