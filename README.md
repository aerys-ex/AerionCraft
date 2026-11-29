# AerionCraft

A Windows launcher for [Minecraft Console Client (MCC)](https://github.com/MCCTeam/Minecraft-Console-Client)
with a themed UI, log view, chat logging, minimap, WASD controls and inventory panel.

Made by **Agio12 (ex.aerys)**.

![AerionCraft screenshot](docs/screenshot.png)

## Requirements
- Windows (uses the .NET Framework compiler that ships with Windows)
- A Minecraft server running in **offline ("cracked") mode**

## Build and run
1. Download MCC from the
   [MCC release 20260929-519](https://github.com/MCCTeam/Minecraft-Console-Client/releases/tag/20260929-519)
   (the Windows x64 `.exe`), rename it to `MinecraftClient.exe` if needed, and put it in this folder.
2. Make sure you extracted everything (do not run from inside a zip).
3. Double-click `build.bat`. It compiles `AerionCraft.cs` into `AerionCraft.exe`.
4. Double-click `AerionCraft.exe`.
5. Enter any username in **Login** (no password), a server address in **Server**, and press **Launch**.

Keep `AerionCraft.exe`, `MinecraftClient.exe` and `MinecraftClient.ini` in the same folder.
`MinecraftClient.ini` is MCC's settings file (Minecraft version is set to 1.19).

## Game panel
The minimap, WASD controls and inventory on the right talk to MCC's built-in MCP server. It starts only after you join a server (it's already enabled in `MinecraftClient.ini`), so the panel shows "MCP server isn't reachable" until then.

## Chat logs
Tick **Save chat log to file** (on by default) and every session is written to a text file in a `logs` folder next to `AerionCraft.exe`, named like `chat-mc.example.org-20261129-111438.txt`. Each line has a timestamp and the colour codes are removed. MCC's own `[MCC]` status lines are left out. Press **Open logs** to open the folder.

## Troubleshooting
- **Use the classic MCC build.** Download it from the [MCC release 20260929-519](https://github.com/MCCTeam/Minecraft-Console-Client/releases/tag/20260929-519), not the MCC 2.0 early-access `Mcc.Cli.exe`: that one ignores `MinecraftClient.ini` and can crash on servers that send a transfer.
- **SmartScreen warning:** the app isn't code-signed. Click "More info" -> "Run anyway".
- **Server won't connect:** test directly in cmd:
  `MinecraftClient.exe YourName - server.address`
  Check that the server is offline-mode and its version matches the one in `MinecraftClient.ini`.

## License
AerionCraft is released under the [MIT License](LICENSE).
Minecraft Console Client is licensed under CDDL-1.0 - see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
Not affiliated with Mojang or Microsoft.
