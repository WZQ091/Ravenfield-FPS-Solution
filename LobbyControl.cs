using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class LobbyControl : IDisposable
    {
        internal const string NormalPlay = "Normal Play";
        private readonly string profile;
        private readonly string peerAddress;
        private int port;
        private string serverPort;
        private readonly Action<string> saveRole;
        private readonly Action<int> saveServerPort;
        private readonly Action<string, int> saveClientEndpoint;
        private readonly Action<IPAddress> applyClientAddress;
        private readonly ManualLogSource log;
        private LobbyTransport transport;
        private string connectAddress;
        private string connectPort;
        private string activeAddress;
        private Task<string> connectionProbe;
        private bool monitorConnection;
        private float nextProbe;
        private string connectionStatus;
        private GameObject inputShield;
        private GameObject previousSelection;
        private string localAddresses;
        private bool clientInMatch;
        private bool hostHasClient;
        private float lastClientHeartbeat;
        private float nextHeartbeat;
        private bool returnHostToMenu;
        private string role;
        private bool visible;
        private Rect window = new Rect(24, 95, 378, 205);
        private string status = "Select a role.";
        private bool captureOnly;
        private string syncedPayload;
        private string sentPayload;
        private string token;
        private string stagedToken;
        private LobbyMatchSettings staged;
        private MapEntryData stagedMap;
        private GameModeParameters stagedParameters;
        private bool launchQueued;
        private string hostState;
        private string hostError;
        private LobbyWorkshop hostWorkshop;
        private float hostWorkshopDeadline;
        private MapEntryData clientMap;
        private GameModeParameters clientParameters;
        private Task<string> request;
        private string requestKind;
        private bool waiting;
        private bool waitingForWorkshop;
        private float deadline;
        private float nextPoll;

        public LobbyControl(bool clientProfile, string storedRole, string peerAddress, int port,
            string savedAddress, int savedClientPort, Action<string> saveRole, Action<int> saveServerPort,
            Action<string, int> saveClientEndpoint, Action<IPAddress> applyClientAddress, ManualLogSource log)
        {
            profile = storedRole == NormalPlay ? NormalPlay : clientProfile ? "Client" : "Server";
            this.peerAddress = peerAddress;
            this.port = port;
            serverPort = port.ToString();
            connectAddress = string.IsNullOrWhiteSpace(savedAddress) ? peerAddress : savedAddress;
            connectPort = savedClientPort.ToString();
            this.saveRole = saveRole;
            this.saveServerPort = saveServerPort;
            this.saveClientEndpoint = saveClientEndpoint;
            this.applyClientAddress = applyClientAddress;
            this.log = log;
            if (storedRole == profile)
                SelectRole(storedRole, persist: false);
        }

        public bool HostLaunchInProgress => role == "Server" && hostState == "loading";

        private void SelectRole(string selected, bool persist = true)
        {
            if (role == selected && transport != null)
                return;
            if (persist)
                saveRole(selected);
            if (selected == NormalPlay && profile == NormalPlay)
            {
                role = NormalPlay;
                status = "Normal play is active.";
                return;
            }
            if (selected != profile)
            {
                transport?.Dispose();
                transport = null;
                monitorConnection = false;
                role = null;
                status = "Role saved. Restart Ravenfield to switch roles.";
                return;
            }

            try
            {
                if (!IPAddress.TryParse(peerAddress, out IPAddress peer) || peer.AddressFamily != AddressFamily.InterNetwork)
                    throw new InvalidOperationException("Set PlayerTest.PeerIPv4 to the other PC.");
                transport = new LobbyTransport(peer, port, selected == "Server");
                activeAddress = peer.ToString();
                if (selected == "Server")
                    localAddresses = LanAddresses();
                role = selected;
                status = selected == "Server" ? $"Listening on TCP {port}. Stay in the main menu." :
                    "Configure Instant Action, then click Sync Configuration.";
            }
            catch (Exception ex)
            {
                transport?.Dispose();
                transport = null;
                if (selected == "Server")
                {
                    role = selected;
                    localAddresses = LanAddresses();
                }
                status = ex.Message;
                log.LogWarning($"Lobby could not start: {ex.Message}");
            }
        }

        public void Update()
        {
            if (Input.GetKeyDown(KeyCode.F10))
                visible = !visible;
            UpdateInputShield();
            if (transport == null)
                return;
            float now = Time.realtimeSinceStartup;
            transport.Update(HandleRequest);
            UpdateConnectionProbe(now);
            if (role == "Server" && hostHasClient && now - lastClientHeartbeat > 20f)
                returnHostToMenu = true;
            if (returnHostToMenu)
            {
                returnHostToMenu = false;
                hostHasClient = false;
                hostState = null;
                stagedToken = null;
                status = "Client left. Server returned to the main menu.";
                if (GameManager.IsIngame(out _))
                    GameManager.ReturnToMenu();
                return;
            }
            if (launchQueued)
            {
                launchQueued = false;
                try
                {
                    log.LogInfo($"Server active lobby Mutators: {staged.ApplyContent()}");
                    GameManager.StartLevel(stagedMap, stagedParameters);
                }
                catch (Exception ex)
                {
                    hostState = "error";
                    status = hostError = ex.GetBaseException().Message;
                    log.LogError($"Server launch failed: {ex}");
                }
            }
            if (request != null && request.IsCompleted)
                FinishRequest();
            if (clientInMatch && request == null && now >= nextHeartbeat)
            {
                nextHeartbeat = now + 2f;
                BeginRequest("alive", token, null);
            }
            if (!waiting)
                return;
            if (now >= deadline)
            {
                waiting = false;
                status = waitingForWorkshop ? "Server Workshop preparation timed out. Check Steam and sync again." :
                    "Server loading timed out. Client stayed in the menu.";
                waitingForWorkshop = false;
                visible = true;
            }
            else if (request == null && now >= nextPoll)
            {
                BeginRequest(waitingForWorkshop ? "sync-status" : "status", token, null);
                nextPoll = now + 0.8f;
            }
        }

        public bool InterceptPlay(MapEntryData map, GameModeParameters parameters)
        {
            if (role != "Client")
                return true;
            visible = true;
            if (transport == null || request != null || waiting)
                return false;
            try
            {
                LobbyMatchSettings settings = LobbyMatchSettings.Capture(map, parameters);
                string payload = JsonUtility.ToJson(settings);
                if (captureOnly)
                {
                    syncedPayload = null;
                    token = Guid.NewGuid().ToString("N");
                    sentPayload = payload;
                    status = "Sending configuration to server...";
                    deadline = Time.realtimeSinceStartup + 900f;
                    BeginRequest("sync", token, payload);
                }
                else if (payload != syncedPayload)
                    status = "Configuration changed. Click Sync Configuration before PLAY.";
                else
                {
                    settings.Resolve(out clientMap, out clientParameters);
                    status = "Starting server...";
                    deadline = Time.realtimeSinceStartup + 180f;
                    BeginRequest("play", token, null);
                }
            }
            catch (Exception ex)
            {
                status = ex.GetBaseException().Message;
                log.LogWarning($"Lobby could not read Instant Action settings: {status}");
            }
            return false;
        }

        public void MarkHostReady()
        {
            if (!HostLaunchInProgress)
                return;
            hostState = "ready";
            status = "Server ready. Client can load the match.";
            log.LogInfo($"Lobby server ready | token={stagedToken}");
        }

        private string HandleRequest(string json)
        {
            try
            {
                if (role != "Server")
                    return Reply("error", "This PC is not set to Server.");
                Message message = JsonUtility.FromJson<Message>(json);
                if (message?.kind == "hello")
                    return Reply("connected", $"Connected to server on port {port}.");
                if (message == null || !Guid.TryParseExact(message.token, "N", out _))
                    return Reply("error", "Invalid lobby request.");
                if (message.kind == "sync")
                {
                    if (HostLaunchInProgress || GameManager.IsInLoadingScreen() ||
                        GameManager.IsIngame(out _) || ModManager.instance == null || !ModManager.instance.contentHasFinishedLoading)
                        return Reply("error", "Server must finish loading content and return to the main menu.");
                    stagedToken = null;
                    hostState = null;
                    staged = JsonUtility.FromJson<LobbyMatchSettings>(message.payload);
                    if (staged == null)
                        return Reply("error", "Invalid match configuration.");
                    staged.ResolveParameters();
                    hostWorkshop = new LobbyWorkshop(staged);
                    stagedToken = message.token;
                    hostState = "workshop";
                    hostWorkshopDeadline = Time.realtimeSinceStartup + 900f;
                    return PrepareHostConfiguration();
                }
                if (stagedToken != message.token)
                    return Reply("error", "No matching configuration. Sync again.");
                if (message.kind == "sync-status")
                    return hostState == "workshop" ? PrepareHostConfiguration() :
                        Reply(hostState, hostState == "error" ? hostError : status);
                if (hostState == "ready" && message.kind == "alive")
                {
                    hostHasClient = true;
                    lastClientHeartbeat = Time.realtimeSinceStartup;
                    return Reply("alive", "");
                }
                if (hostState == "ready" && message.kind == "leave")
                {
                    returnHostToMenu = true;
                    return Reply("left", "");
                }
                if (message.kind == "play" && hostState == "synced")
                {
                    if (GameManager.IsIngame(out _) || GameManager.IsInLoadingScreen())
                        return Reply("error", "Return the server to the main menu first.");
                    if (staged.flags)
                        return Reply("error", "Turn off Configure Flags for unattended launch.");
                    hostState = "loading";
                    status = "Loading host match...";
                    launchQueued = true;
                }
                if (message.kind != "status" && message.kind != "play")
                    return Reply("error", "Unknown lobby request.");
                return Reply(hostState, hostState == "error" ? hostError : status);
            }
            catch (Exception ex)
            {
                log.LogWarning($"Lobby request refused: {ex.GetBaseException().Message}");
                return Reply("error", ex.GetBaseException().Message);
            }
        }

        private string PrepareHostConfiguration()
        {
            try
            {
                if (Time.realtimeSinceStartup >= hostWorkshopDeadline)
                    throw new InvalidOperationException("Steam Workshop preparation timed out on the server.");
                if (GameManager.IsIngame(out _) || GameManager.IsInLoadingScreen() || ModManager.instance == null)
                    throw new InvalidOperationException("Return the server to the main menu and sync again.");
                string progress = hostWorkshop.Prepare();
                if (progress != null)
                {
                    status = progress;
                    return Reply("workshop", status);
                }

                staged.Resolve(out stagedMap, out stagedParameters);
                staged.ValidateMutators();
                hostState = "synced";
                status = $"Configuration received: {stagedMap.GetName()} / {stagedParameters.gameMode.name}";
                log.LogInfo($"Lobby configuration synced | {status} | playerTeam={stagedParameters.playerTeam} | bots={stagedParameters.GetTeamCount0()}/{stagedParameters.GetTeamCount1()} | respawn={stagedParameters.GetRespawnTime()}");
                return Reply("synced", status);
            }
            catch (Exception ex)
            {
                hostState = "error";
                status = hostError = ex.GetBaseException().Message;
                log.LogWarning($"Lobby configuration could not be prepared: {status}");
                return Reply("error", status);
            }
        }

        private static string Reply(string state, string detail) =>
            JsonUtility.ToJson(new Message { status = state, detail = detail });

        private void BeginRequest(string kind, string id, string payload)
        {
            requestKind = kind;
            request = transport.Request(JsonUtility.ToJson(new Message { kind = kind, token = id, payload = payload }));
        }

        private void FinishRequest()
        {
            Task<string> completed = request;
            string kind = requestKind;
            request = null;
            try
            {
                if (kind == "alive")
                {
                    _ = completed.Exception;
                    return;
                }
                if ((kind == "status" || kind == "sync-status") && !waiting)
                    return;
                var reply = JsonUtility.FromJson<Message>(completed.GetAwaiter().GetResult());
                if (reply.status == "error")
                {
                    waiting = false;
                    waitingForWorkshop = false;
                    status = reply.detail;
                    visible = true;
                }
                else if (kind == "hello" && reply.status == "connected")
                {
                    connectionStatus = "Connected";
                    applyClientAddress(IPAddress.Parse(activeAddress));
                    status = reply.detail + " Open Instant Action and sync configuration.";
                }
                else if ((kind == "sync" || kind == "sync-status") && reply.status == "workshop")
                {
                    waiting = true;
                    waitingForWorkshop = true;
                    status = reply.detail;
                    nextPoll = Time.realtimeSinceStartup + 2f;
                }
                else if ((kind == "sync" || kind == "sync-status") && reply.status == "synced")
                {
                    waiting = false;
                    waitingForWorkshop = false;
                    syncedPayload = sentPayload;
                    status = "Configuration synced. Click PLAY in Instant Action.";
                }
                else if (reply.status == "ready" && (kind == "play" || kind == "status"))
                {
                    waiting = false;
                    visible = false;
                    status = "Server ready. Loading client...";
                    log.LogInfo($"Lobby client loading after server readiness | token={token}");
                    try
                    {
                        var settings = JsonUtility.FromJson<LobbyMatchSettings>(syncedPayload);
                        log.LogInfo($"Client active lobby Mutators: {settings.ApplyContent()}");
                        GameManager.StartLevel(clientMap, clientParameters);
                        clientInMatch = true;
                        nextHeartbeat = Time.realtimeSinceStartup;
                    }
                    catch (Exception ex)
                    {
                        visible = true;
                        status = "Client launch failed: " + ex.GetBaseException().Message;
                    }
                }
                else if ((kind == "play" || kind == "status") && reply.status == "loading")
                {
                    waiting = true;
                    status = "Waiting for server to finish loading...";
                }
                else
                {
                    waiting = false;
                    waitingForWorkshop = false;
                    status = "Unexpected server response. Sync configuration again.";
                }
            }
            catch (Exception ex)
            {
                if (kind == "sync-status")
                {
                    status = "Reconnecting to check server Workshop progress...";
                    nextPoll = Time.realtimeSinceStartup + 2f;
                }
                else if (kind == "status" || kind == "play")
                {
                    waiting = true; // A lost PLAY response may still have started the server.
                    status = "Waiting for server connection...";
                }
                else
                    status = "Could not reach server: " + ex.GetBaseException().Message;
            }
        }

        public void Draw()
        {
            if (visible)
                window = GUILayout.Window(420310, window, DrawWindow, "Who I am?");
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginHorizontal();
            GUI.enabled = !waiting && request == null;
            if (GUILayout.Button("Server"))
                SelectRole("Server");
            if (GUILayout.Button("Client"))
                SelectRole("Client");
            if (GUILayout.Button(NormalPlay))
                SelectRole(NormalPlay);
            GUILayout.EndHorizontal();
            GUILayout.Space(6);
            GUILayout.Label($"Role: {role ?? "Not selected"}");
            if (role == "Server")
            {
                GUILayout.Label($"LAN: {localAddresses}");
                GUILayout.BeginHorizontal();
                GUILayout.Label("Server TCP port");
                serverPort = GUILayout.TextField(serverPort ?? "", 5, GUILayout.Width(65));
                GUILayout.EndHorizontal();
            }
            if (role == "Client")
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Server IP");
                connectAddress = GUILayout.TextField(connectAddress ?? "", 45);
                GUILayout.Label("Port");
                connectPort = GUILayout.TextField(connectPort ?? "", 5, GUILayout.Width(55));
                if (!clientInMatch && GUILayout.Button("Connect"))
                    Connect();
                GUILayout.EndHorizontal();
                GUILayout.Label(connectionStatus ?? "Disconnected");
            }
            if ((role == "Server" || role == "Client") && GUILayout.Button("Save Settings"))
                SaveSettings();
            if (role == "Client" && GUILayout.Button("Sync Configuration"))
            {
                InstantActionConfigMenu menu = InstantActionConfigMenu.instance;
                if (menu == null || !menu.isActiveAndEnabled || !menu.gameObject.activeInHierarchy)
                    status = "Open Instant Action and choose the match settings first.";
                else
                {
                    captureOnly = true;
                    try { menu.StartGame(); }
                    catch (Exception ex) { status = ex.GetBaseException().Message; }
                    finally { captureOnly = false; }
                }
            }
            GUI.enabled = true;
            GUILayout.Label(status);
            if (waiting && GUILayout.Button("Cancel Waiting"))
            {
                waiting = false;
                status = waitingForWorkshop ? "Workshop wait canceled. Steam may continue downloading." :
                    "Client waiting canceled. Server may have started.";
                waitingForWorkshop = false;
            }
            GUILayout.Label("Press F10 to open or close the menu");
            if (GUILayout.Button("Close"))
                visible = false;
            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private void Connect()
        {
            if (!IPAddress.TryParse(connectAddress, out IPAddress ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                !int.TryParse(connectPort, out int targetPort) || targetPort < 1 || targetPort > 65535)
            {
                status = "Enter a valid IPv4 address and port.";
                return;
            }
            status = "Checking server connection...";
            connectionStatus = "Connecting...";
            monitorConnection = true;
            connectionProbe = null;
            nextProbe = Time.realtimeSinceStartup + 1f;
            transport?.Dispose();
            transport = new LobbyTransport(ip, targetPort, false);
            activeAddress = ip.ToString();
            syncedPayload = null;
            BeginRequest("hello", null, null);
        }

        private void UpdateConnectionProbe(float now)
        {
            if (role != "Client" || !monitorConnection)
                return;
            if (connectionProbe != null && connectionProbe.IsCompleted)
            {
                try
                {
                    string reply = connectionProbe.GetAwaiter().GetResult();
                    connectionStatus = JsonUtility.FromJson<Message>(reply)?.status == "connected" ? "Connected" : "Disconnected";
                }
                catch
                {
                    connectionStatus = "Disconnected";
                }
                connectionProbe = null;
            }
            if (connectionProbe == null && now >= nextProbe)
            {
                nextProbe = now + 1f;
                connectionProbe = transport.Request(JsonUtility.ToJson(new Message { kind = "hello" }), probe: true);
            }
        }

        private void SaveSettings()
        {
            if (role == "Client")
            {
                if (!IPAddress.TryParse(connectAddress, out IPAddress ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                    !TryReadPort(connectPort, out int clientPort))
                {
                    status = "Enter a valid IPv4 address and port.";
                    return;
                }
                saveClientEndpoint(ip.ToString(), clientPort);
                status = "Client settings saved.";
                return;
            }

            if (!TryReadPort(serverPort, out int newPort))
            {
                status = "Enter a port between 1 and 65535.";
                return;
            }
            if (newPort != port || transport == null)
            {
                if (HostLaunchInProgress || GameManager.IsIngame(out _) || GameManager.IsInLoadingScreen())
                {
                    status = "Return to the main menu before changing the server port.";
                    return;
                }
                try
                {
                    if (!IPAddress.TryParse(peerAddress, out IPAddress peer) || peer.AddressFamily != AddressFamily.InterNetwork)
                    {
                        status = "Set PlayerTest.PeerIPv4 to the other PC first.";
                        return;
                    }
                    var replacement = new LobbyTransport(peer, newPort, true);
                    transport?.Dispose();
                    transport = replacement;
                    port = newPort;
                    stagedToken = null;
                    hostState = null;
                }
                catch (SocketException ex)
                {
                    status = $"Could not listen on TCP {newPort}: {ex.SocketErrorCode}.";
                    return;
                }
            }
            saveServerPort(port);
            status = $"Settings saved. Listening on TCP {port}.";
        }

        private static bool TryReadPort(string value, out int result) =>
            int.TryParse(value, out result) && result > 0 && result <= 65535;

        private void UpdateInputShield()
        {
            if (!visible)
            {
                ReleaseInputShield();
                return;
            }
            if (inputShield == null)
            {
                previousSelection = EventSystem.current?.currentSelectedGameObject;
                inputShield = new GameObject("Lobby input shield", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
                Object.DontDestroyOnLoad(inputShield);
                var canvas = inputShield.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = short.MaxValue;
                var hitArea = new GameObject("Modal hit area", typeof(RectTransform), typeof(Image), typeof(Selectable));
                hitArea.transform.SetParent(inputShield.transform, false);
                var rect = hitArea.GetComponent<RectTransform>();
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = rect.offsetMax = Vector2.zero;
                var image = hitArea.GetComponent<Image>();
                image.color = Color.clear;
                image.canvasRenderer.cullTransparentMesh = false;
                hitArea.GetComponent<Selectable>().navigation = new Navigation { mode = Navigation.Mode.None };
            }
            EventSystem events = EventSystem.current;
            GameObject shieldHitArea = inputShield.transform.GetChild(0).gameObject;
            var shieldRect = shieldHitArea.GetComponent<RectTransform>();
            if (role == "Client" && syncedPayload != null)
            {
                shieldRect.offsetMin = new Vector2(window.xMin, Screen.height - window.yMax);
                shieldRect.offsetMax = new Vector2(window.xMax - Screen.width, -window.yMin);
                if (events != null && events.currentSelectedGameObject == shieldHitArea)
                    events.SetSelectedGameObject(previousSelection != null && previousSelection.activeInHierarchy ? previousSelection : null);
                return;
            }
            shieldRect.offsetMin = shieldRect.offsetMax = Vector2.zero;
            if (events != null)
            {
                if (events.currentSelectedGameObject != shieldHitArea)
                    events.SetSelectedGameObject(shieldHitArea);
            }
        }

        private void ReleaseInputShield()
        {
            if (inputShield == null)
                return;
            EventSystem events = EventSystem.current;
            if (events != null && events.currentSelectedGameObject == inputShield.transform.GetChild(0).gameObject)
                events.SetSelectedGameObject(previousSelection != null && previousSelection.activeInHierarchy ? previousSelection : null);
            inputShield.SetActive(false);
            Object.Destroy(inputShield);
            inputShield = null;
            previousSelection = null;
        }

        internal void LeaveClientMatch()
        {
            if (!clientInMatch || transport == null)
                return;
            clientInMatch = false;
            _ = transport.Request(JsonUtility.ToJson(new Message { kind = "leave", token = token })).ContinueWith(
                completed => { _ = completed.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            syncedPayload = null;
        }

        private static string LanAddresses()
        {
            try
            {
                var addresses = Array.FindAll(Dns.GetHostAddresses(Dns.GetHostName()),
                    address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
                return addresses.Length == 0 ? "--" : string.Join(", ", Array.ConvertAll(addresses, address => address.ToString()));
            }
            catch (SocketException) { return "--"; }
        }

        public void Dispose()
        {
            ReleaseInputShield();
            LeaveClientMatch();
            transport?.Dispose();
        }

        [Serializable]
        private sealed class Message
        {
            public string kind;
            public string token;
            public string payload;
            public string status;
            public string detail;
        }
    }
}

