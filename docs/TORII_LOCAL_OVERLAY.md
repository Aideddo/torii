# Local Analysis Overlays

Windows clients can export a small, read-only gameplay snapshot for compatible
external analysis overlays. Enable **Allow local analysis overlays (Windows)**
under Settings > Online > Integrations. It defaults to off and takes effect
without restarting. Other platforms do not start the listener.

This is a data integration, not an in-game analyzer or bundled overlay. It needs
a compatible external application. The Torii Keys overlay adapter is being
developed in `ShikkesoraSIM/toriikeys-map-analyzer-overlay`; existing upstream
overlay releases do not automatically support this protocol.

## Protocol

The pipe name is `Torii.Overlay.v1.<process-id>`. Access is restricted to the
current Windows user. There is no TCP listener. Programs already running as that
user are inside the trust boundary; this is not a sandbox against those programs.

Each connection carries one request and one response: a four-byte little-endian
signed byte count followed by UTF-8 JSON. Requests are limited to 4096 bytes,
responses to 16 MiB, and selected beatmap text to 8 MiB. Connected requests time
out after three seconds. Disabling the setting cancels the listener.

Requests:

```json
{"schema":1,"command":"snapshot"}
{"schema":1,"command":"beatmap","hash":"selected-map-md5"}
```

The response envelope contains `schema`, `processId`, `capturedAt` (UTC),
`payload`, `hash`, `rawBeatmap`, and `error`. The snapshot payload provides
selected-map identity/metadata, raw difficulty settings, mods and settings,
effective playback rate, screen/gameplay state, time, and basic score counters.
Rate-adjusted analysis is the consumer's responsibility. No credentials, chat,
arbitrary file reads, or writable game actions are available.

The `beatmap` command returns only the selected map's stored `.osu` text. A
mismatched hash or missing path returns `beatmap_changed`. Consumers must check
schema, process ID, freshness, and map identity and must not mix different client
instances. Hit-error/UR and per-column input events are not exported. Results
are not a complete export of a viewed historical score.

Additive fields can preserve schema 1 compatibility; breaking changes require
a new schema and consumer coordination. Runtime or audio-backend changes alone
do not require new memory offsets, since this protocol does not read game memory.

## Verification

`ToriiOverlayPipeServerTest` covers actual pipe roundtrips and rejection of
unsupported schemas and commands without invoking the game callback. It does
not create a window or play audio.

Before publishing an external overlay package, manually validate map selection,
custom DT/HT settings, mania key counts/converts, gameplay/pause/retry, source
switches, and reconnects with both release streams. Automated transport tests
do not substitute for that in-game acceptance.
