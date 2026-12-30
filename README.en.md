# Emby Watch Together

[中文](README.md) · English

Watch together with another person on the same Emby Server using separate accounts. The plugin syncs pause, resume, and playback position, and tries to bring the other viewer along when the primary user switches videos. No separate sync service is required.

![Watch Together room page preview](docs/images/watch-together-preview.png)

## Choose a version

| Channel | Download | For whom |
| --- | --- | --- |
| Stable | [v1.8.1.0](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.0) · [notes](docs/releases/v1.8.1.0.md) | First installs and everyday use |
| Beta | [v1.8.1.16](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.16) · [notes](docs/releases/v1.8.1.16.md) | Adds optional `startupPending` playback-readiness coordination (25s bounded initial ACK window that tightens back to 4s on ready) to the WebSocket v1 real-time sync channel, fixing follower startup hang when joining a paused host. |

## Install

1. Download `EmbyWatchTogether.zip` from the selected release.
2. Stop Emby Server. Extract `Emby.Plugins.WatchTogether.dll` directly into the `plugins` folder in the server data directory. If upgrading, back up the old DLL first.
3. Start Emby Server and confirm the plugin has loaded under **Dashboard → Plugins → Watch Together**.

## Get started

1. Open **Watch Together** from the Emby user menu (it may appear as “同映”).
2. Have an administrator create a room, or have one person generate an invite code and the other accept it under **Invitations**.
3. Open the same video on both accounts. Select **Join room** if needed and wait for playback to sync.

## Docs and help

[User guide: rooms, updates, languages, and troubleshooting](docs/user-guide.md#english) · [Client compatibility](docs/client-compatibility.md) · [Release history](docs/releases/README.md) · [Development and translation](docs/README.md)

[Apache License 2.0](LICENSE)
