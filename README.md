# Ravenfield Bot Diagnostics

將 Ravenfield 的 Bot 模擬放在第二台電腦執行。玩家端可在 F10 選單切換 Server、Client 或 Normal Play。

## 安裝

1. 兩台電腦先安裝適用於 Ravenfield 的 BepInEx 5。
2. 將同一版 `Ravenfield.BotDiagnostics.dll` 放進兩端遊戲目錄的 `BepInEx\plugins\`。
3. 啟動遊戲一次，讓插件產生 `BepInEx\config\local.ravenfield.botdiagnostics.cfg`。在兩端各自設定 `[PlayerTest] PeerIPv4` 為對方的區網 IP。
4. 在 F10 分別選擇 Client 和 Server，重啟遊戲。由 Client 連線並在 Instant Action 同步設定後開局。

## 編譯

需要 .NET SDK，以及本機安裝的 Ravenfield 和 BepInEx。若遊戲不在 Steam 的預設位置，指定你的遊戲目錄：

```powershell
dotnet build Ravenfield.BotDiagnostics.csproj -c Release '-p:RavenfieldDir=D:\SteamLibrary\steamapps\common\Ravenfield'
```

輸出位於 `bin/Release/net48/Ravenfield.BotDiagnostics.dll`。 `BotSender/` 和 `BotReceiver/` 是可選的命令列工具。
