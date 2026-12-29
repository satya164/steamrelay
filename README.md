# Steam Relay

Monitor Steam downloads on your Windows PC from Home Assistant.

![Steam download queue and speed graph](docs/downloads.png)

![Home Assistant settings](docs/settings.png)

## Features

- Download queue, progress, and speed in Home Assistant.
- Support for multiple Steam libraries.
- Automatic device discovery over MQTT.

## Setup

Download the [latest nightly build](https://github.com/satya164/steamrelay/releases/latest/download/SteamRelay-win-x64.zip), extract the zip file and run `SteamRelay.exe`.

You'll need to set up the [MQTT integration](https://www.home-assistant.io/integrations/mqtt/) in Home Assistant and connect Steam Relay to the same broker.

Once connected, you'll find a device named "Steam" followed by your PC's name under **Settings > Devices & services > MQTT > Devices**.

To show the download queue on your dashboard, add a manual card and paste the contents of [Dashboard.yaml](docs/Dashboard.yaml). Replace `sensor.replace_with_downloads_entity` with the entity ID of the Downloads sensor.

Steam doesn't always update download progress while a game is downloading. In that case, Steam Relay estimates the progress using the speed reported in Steam's logs. The dashboard card shows a `~` next to estimates.

## Requirements

- Windows 11 (x64) with Steam installed
- Home Assistant with MQTT discovery enabled

## Development workflow

The project requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

To build and run the app, run:

```powershell
dotnet restore --locked-mode
dotnet run --project src/SteamRelay.csproj --no-restore
```

To run the tests, you'll need [Mosquitto](https://mosquitto.org/download/) 2.x on your PATH or the `MOSQUITTO_EXE` environment variable set to the path to `mosquitto.exe`.

```powershell
dotnet test
```

To build a standalone executable, run:

```powershell
dotnet publish src/SteamRelay.csproj -c Release -o artifacts
```

You'll find `SteamRelay.exe` in the `artifacts` folder. To update an existing installation, run `.\Update.ps1 -InstallDirectory <folder>` with the folder containing the executable.
