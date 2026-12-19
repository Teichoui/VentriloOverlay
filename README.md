# Ventrilo Overlay

A small always-on-top bar for the Ventrilo 5 client. Drag it over a game to see who is talking in your current channel, and to catch people joining or leaving.

The bar does not take focus. It has no taskbar button. A green icon sits in the notification area (often under the hidden-icons arrow).

## What it shows

- **Talking.** Names of people speaking in the channel you are in.
- **Server.** Lines from Ventrilo's chat such as `10:55 AM  Aedina joined the server`. The clock on the chat line decides how long it stays up (about five minutes). Older history is ignored.
- **Your channel.** `Aedina joined your channel` or `Aedina left your channel` when someone moves into or out of your channel. Those moves are not written in chat, so they have no clock and stay up for about 45 seconds.

People already in your channel when the overlay starts are not announced.

## Requirements

- Windows 11. The window capture this app uses is not available on Windows 10.
- [Ventrilo Client 5](https://www.ventrilo.com/), restored (not minimized). It can sit behind the game.
- Your name visible in the channel list. Scroll until the You badge is on screen or channel detection stops.
- The whole current channel visible. If the channel is taller than the list, join and leave notices for that channel pause until every member is on screen.
- The Chat tab visible if you want server join and leave lines.

Borderless and windowed games keep the bar visible. Exclusive fullscreen can cover it.

## Use

- Drag the bar with the left mouse button.
- Right-click the bar, or left-click the green tray icon, for the menu.
- **Let clicks pass through** so the game receives clicks on the bar. Toggle it with Ctrl+Shift+V.
- **Hide when nobody is talking** hides the bar while it is quiet. Join and leave notices keep it visible.
- **Exit** closes it. The tray icon is the way back to the menu when the bar is hidden.

Position and those two options are saved in `%APPDATA%\VentriloOverlay\settings.json`.

## Build

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet publish VentriloOverlay.csproj -c Release -r win-x64 --self-contained true -o publish
.\publish\VentriloOverlay.exe
```

`dotnet run --project VentriloOverlay.csproj` also works while you are changing it.

The self-test is a windowed program, so PowerShell does not wait for it. Run it with:

```powershell
Start-Process .\publish\VentriloOverlay.exe -ArgumentList --selftest -Wait -NoNewWindow
```

## How it works

Ventrilo 5 does not publish a "who is talking" API. The overlay captures the Ventrilo window and reads the status dots and the chat text. It does not inject into the client.

Only speakers in your current channel are listed. A server connect or disconnect is read from chat (`joined the chat` / `left the chat`). A move into your channel is read from the channel list.
