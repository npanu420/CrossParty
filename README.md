# CrossParty

CrossParty is an unofficial Windows client for PlayStation Network parties. It lets you sit in a party with your friends from a PC, talk to them over voice chat and watch the screen they are sharing from their PS5, all without running the PlayStation App inside an Android emulator.

I started it because the only way to watch a friend's Share Screen on a computer was to keep BlueStacks or LDPlayer open in the background just for the PS App, which is heavy, laggy and caps the stream at a low resolution most of the time. CrossParty talks to the same PSN services the mobile app uses and renders the stream natively, up to 1080p at 30 fps.

![Watching a friend's Share Screen inside a party](docs/screenshots/main.png)

## What it does

You sign in with your PlayStation account through Sony's own login page, shown in a small embedded browser window, so two-step verification works as usual and your password never passes through the app. Once you are in, the main window shows your friends list. Pick a friend and create a party: CrossParty opens a private party and sends them an invite, which they can accept from the console.

When someone in the party starts Share Screen, the video starts playing on its own. You can switch quality, pop the stream out into a picture-in-picture window or go fullscreen. The game audio from the share has its own volume and mute controls. There is also a "capture only" mode that sends the share audio to a virtual output device instead of your headphones, which is handy if you want OBS or Discord to pick up the game sound without hearing it twice yourself.

Party voice chat works in both directions. You can choose which microphone and output device to use from the settings menu. The interface is available in English and Italian.

Reactions from the mobile app are not supported yet and are disabled for now.

| Friend profile | Sign in |
|---|---|
| ![Friend profile panel](docs/screenshots/profile.png) | ![Sign in screen](docs/screenshots/login.png) |

The player names in these screenshots are made up for the demo, and the video frame is a Grand Theft Auto VI screenshot used for illustration only. Grand Theft Auto is a trademark of Take-Two Interactive.

## Requirements

You need Windows 10 or 11 with the Microsoft Edge WebView2 runtime (already present on most systems) and the .NET 8 SDK to build from source. Video decoding is handed off to FFmpeg, so `ffmpeg.exe` has to be either on your `PATH`, next to the executable, or pointed to by the `PSAPP_FFMPEG` environment variable. On a recent Windows install the quickest way to get it is `winget install Gyan.FFmpeg`.

The "capture only" audio mode needs a virtual output device to send audio to. Steam Streaming Speakers works, and so does any virtual cable driver.

## Building and running

To run straight from the source tree:

```
dotnet run --project src/PsApp.Windows
```

When run this way the app keeps its data in a `secrets` folder at the root of the repository, which is excluded from git.

To produce the single self-contained executable used for releases:

```
dotnet publish src/PsApp.Windows -p:PublishProfile=Release
```

The result ends up in the `publish` folder. This build has no debug symbols or local paths baked in, and it stores its data under `%LOCALAPPDATA%\Party Viewer` instead of looking for the repository. Your login tokens and settings never end up inside the executable, so it is safe to share.

There is also a small command line tool in `src/PsApp.Cli` that I used while figuring out the protocol. It can log in, list friends, create a party, watch a share or run a few offline self tests. Run it with `dotnet run --project src/PsApp.Cli -- <command>` and look at `Program.cs` for the list of commands. It is meant for development, not for everyday use.

## How it works

The project is split into three parts. `PsApp.Core` holds everything that talks to PSN: authentication, the social and party session APIs, the push channel that delivers party events, the protoo signaling used by the Share Screen servers, the WebRTC receiver built on SIPSorcery, the voice chat and the audio and video plumbing. `PsApp.Windows` is the WPF desktop app on top of it. `PsApp.Cli` is the developer tool mentioned above.

Share Screen turned out to be fairly standard WebRTC. The streaming console publishes to a mediasoup SFU run by Sony, and viewers connect as plain receive-only peers after a short REST handshake. Voice chat is a direct peer connection between party members, with a Sony relay as a fallback. A more detailed write-up of the protocol, as far as I understand it, is in [docs/PROTOCOL.md](docs/PROTOCOL.md).

Your login tokens and a randomly generated device identifier are stored locally in plain JSON files. Nothing is sent anywhere other than Sony's own servers.

## Disclaimer

CrossParty is a personal interoperability project. It is not made, endorsed or supported by Sony Interactive Entertainment, and "PlayStation", "PS5" and "PlayStation Network" are trademarks of their respective owners. The app relies on private PSN APIs that can change or break at any time, and using a third party client may go against the PlayStation Network terms of service. I would suggest trying it with a secondary account first. Use it at your own risk.

This repository does not contain any code, keys, binaries or assets from Sony. Everything here was written from scratch based on observing how the official app communicates.

## License

CrossParty is released under the MIT License, see [LICENSE](LICENSE). The third party libraries it depends on are covered by their own licenses, listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
