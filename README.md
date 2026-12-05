[English](./README-zh.md) | **中文**

# Ravenfield FPS Solution (AI Slop)

Requires two PCs—one acting as the Client and one as the Server—so the Server handles bot simulation and sends the data back to the Client. Similar to how classic dedicated game servers work, this bypasses Ravenfield's single-core bot calculation bottleneck and helps fix low FPS.

## Installation

1. Install BepInEx 5 for Ravenfield on both PCs.
2. Place the same version of `Ravenfield.BotDiagnostics.dll` into `BepInEx\plugins\` inside the game folder on both machines.
3. Launch the game once (optional) so the plugin generates `BepInEx\config\local.ravenfield.botdiagnostics.cfg`. On each machine, set `[PlayerTest] PeerIPv4` to the other machine's LAN IP address.
4. Press `F10` on the main menu to open the plugin menu, select **Client** on one PC and **Server** on the other (or choose to disable the plugin), then restart the game.
5. In the plugin menu, the Server can set the port, and the Client can set the target IP and port. Once configured, use the Client to sync the Server's settings and start the match.

## Building

Requires the .NET SDK, along with a local installation of Ravenfield and BepInEx. If the game is not in the default Steam directory, specify your game path:

```powershell
dotnet build Ravenfield.BotDiagnostics.csproj -c Release '-p:RavenfieldDir=X:\SteamLibrary\steamapps\common\Ravenfield'
