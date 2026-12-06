# Ravenfield FPS Solution （AI slop)

需要两台电脑和两个拥有ravenfield的steam账号，一台用来当客户端，一台用来当伺服器端，让伺服器端来运算bot然后把数据传回客户端，类似于经典游戏伺服器的运作原理，从而解决了Ravenfield只允许单核心运算bot导致的低帧问题。

## 安装

1. 两台电脑先安装适用于 Ravenfield 的 BepInEx 5核心。
2. 将同一版 `Ravenfield.BotDiagnostics.dll` 放进两端游戏目录的 `BepInEx\plugins\`。
3. 启动游戏一次，(可忽略）让插件产生 `BepInEx\config\local.ravenfield.botdiagnostics.cfg`。在两端各自设定 `[PlayerTest] PeerIPv4` 为对方的区网 IP。
4. 在游戏主菜单按 F10 可打开本插件菜单，分别选择 Client 和 Server，或者可选不使用本插件，选择后重启游戏。
5. 在本插件菜单里，服务端可指定端口，客户端可指定连接IP以及端口，配置好后由客户端来同步伺服器的设置，以及开始游戏。

## 编译

需要 .NET SDK，以及本机安装的 Ravenfield 和 BepInEx。若游戏不在 Steam 的预设位置，指定你的游戏目录：

```powershell
dotnet build Ravenfield.BotDiagnostics.csproj -c Release '-p:RavenfieldDir=X:\SteamLibrary\steamapps\common\Ravenfield'
```

输出位于 `bin/Release/net48/Ravenfield.BotDiagnostics.dll`。 `BotSender/` 和 `BotReceiver/` 是可选的命令列工具。

# 我想说:
我没任何code技能，我只是受够了这个游戏加多mods之后的低帧问题，才会做这个工具，我知道AI写的东西观感很恶劣，但是我不是能掌握写代码技能的人。抱歉之前说要放弃的想法，这个专案依靠我从我朋友那借的ChatGPT Pro来实现，如果他还愿意让我烧掉70%的用量来完善这个工具的话，我会继续尝试修补，如果他拒绝让我再使用的话，那我也没办法，此专案就不会更新。
