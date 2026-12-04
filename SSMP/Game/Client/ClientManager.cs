using System;
using System.Collections.Generic;
using System.Diagnostics;
using GlobalEnums;
using Steamworks;
using SSMP.Animation;
using SSMP.Api.Client;
using SSMP.Api.Server;
using SSMP.Eventing;
using SSMP.Fsm;
using SSMP.Game.Client.Entity;
using SSMP.Game.Client.Save;
using SSMP.Game.Command.Client;
using SSMP.Game.Server;
using SSMP.Game.Settings;
using SSMP.Hooks;
using SSMP.Internals;
using SSMP.Logging;
using SSMP.Networking.Client;
using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Data;
using SSMP.Networking.Packet.Update;
using SSMP.Networking.Transport.Common;
using SSMP.Networking.Transport.HolePunch;
using SSMP.Networking.Transport.SteamP2P;
using SSMP.Networking.Transport.UDP;
using SSMP.Ui;
using SSMP.Util;
using UnityEngine;
using UnityEngine.SceneManagement;
using Logger = SSMP.Logging.Logger;
using Math_Vector2 = SSMP.Math.Vector2;
using Object = UnityEngine.Object;
using Vector2 = SSMP.Math.Vector2;

namespace SSMP.Game.Client;

/// <summary>
/// Class that manages the client state (similar to ServerManager).
/// </summary>
internal class ClientManager : IClientManager {
    #region Internal client manager variables and properties

    /// <summary>
    /// The net client instance.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// The packet manager instance for registering packet handler when we connect to a server.
    /// </summary>
    private readonly PacketManager _packetManager;

    /// <summary>
    /// The UI manager instance.
    /// </summary>
    private readonly UiManager _uiManager;

    /// <summary>
    /// The current server settings.
    /// </summary>
    private readonly ServerSettings _serverSettings;

    /// <summary>
    /// The loaded mod settings.
    /// </summary>
    private readonly ModSettings _modSettings;

    /// <summary>
    /// The player manager instance.
    /// </summary>
    private readonly PlayerManager _playerManager;

    /// <summary>
    /// The animation manager instance.
    /// </summary>
    private readonly AnimationManager _animationManager;

    /// <summary>
    /// The map manager instance.
    /// </summary>
    private readonly MapManager _mapManager;

    /// <summary>
    /// The entity manager instance.
    /// </summary>
    private readonly EntityManager _entityManager;

    /// <summary>
    /// The save manager instance.
    /// </summary>
    private readonly SaveManager _saveManager;

    /// <summary>
    /// The pause manager instance.
    /// </summary>
    private readonly PauseManager _pauseManager;

    /// <summary>
    /// The game patcher instance.
    /// </summary>
    private readonly GamePatcher _gamePatcher;

    /// <summary>
    /// The FSM patcher instance.
    /// </summary>
    private readonly FsmPatcher _fsmPatcher;

    /// <summary>
    /// The client addon manager instance.
    /// </summary>
    private readonly ClientAddonManager _addonManager;

    /// <summary>
    /// The client command manager instance.
    /// </summary>
    private readonly ClientCommandManager _commandManager;

    /// <summary>
    /// Dictionary containing a mapping from user IDs to the client player data.
    /// </summary>
    private readonly Dictionary<ushort, ClientPlayerData> _playerData;

    /// <summary>
    /// Whether we are automatically connected to an in-game hosted server.
    /// This is used to determine whether to apply save data from the server to the client and warp them to a bench.
    /// </summary>
    private bool _autoConnect;

    /// <summary>
    /// Stores the fallback address (IP:Port) of the last connection attempt for automatic retries.
    /// </summary>
    private string? _lastFallbackAddress;

    /// <summary>
    /// The username that was last used to connect with.
    /// </summary>
    private string? _username;

    /// <summary>
    /// Keeps track of the last updated location of the local player object.
    /// </summary>
    private Vector3 _lastPosition;

    /// <summary>
    /// Whether the position was sent once more after the local player stopped moving.
    /// </summary>
    private bool _stopPositionSent = true;

    /// <summary>
    /// Stopwatch to keep track of the last time that the position of the local player object was updated.
    /// Used to throttle position updates to 60 Hz maximum to avoid having to update the packet every frame.
    /// </summary>
    private readonly Stopwatch _lastPositionStopwatch;

    /// <summary>
    /// Keeps track of the last updated scale of the local player object.
    /// </summary>
    private Vector3 _lastScale;

    /// <summary>
    /// The last scene that the player was in, to check whether we should be sending that we left a certain scene.
    /// </summary>
    private string? _lastScene;

    /// <summary>
    /// Whether full synchronisation is enabled for the server we are connected to.
    /// </summary>
    private bool _fullSynchronisation;

    /// <summary>
    /// Whether we have already determined whether we are scene host or not for the entity system.
    /// </summary>
    private bool _sceneHostDetermined;

    #endregion

    #region IClientManager properties

    /// <inheritdoc />
    public IPlayerManager PlayerManager => _playerManager;

    /// <inheritdoc />
    public IMapManager MapManager => _mapManager;

    /// <inheritdoc />
    public IServerSettings ServerSettings => _serverSettings;

    /// <inheritdoc />
    public IModSettings ModSettings => _modSettings;

    /// <inheritdoc />
    public string Username => !_netClient.IsConnected
        ? throw new Exception("Client is not connected, username is undefined")
        : _username!;

    /// <inheritdoc />
    public IReadOnlyCollection<IClientPlayer> Players => _playerData.Values;

    /// <inheritdoc />
    public event Action? ConnectEvent;

    /// <inheritdoc />
    public event Action? DisconnectEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer>? PlayerConnectEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer>? PlayerDisconnectEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer>? PlayerEnterSceneEvent;

    /// <inheritdoc />
    public event Action<IClientPlayer>? PlayerLeaveSceneEvent;

    /// <inheritdoc />
    public Team Team => _playerManager.LocalPlayerTeam;

    #endregion

    public ClientManager(
        NetClient netClient,
        PacketManager packetManager,
        UiManager uiManager,
        ServerSettings serverSettings,
        ModSettings modSettings
    ) {
        _netClient = netClient;
        _packetManager = packetManager;
        _uiManager = uiManager;
        _serverSettings = serverSettings;
        _modSettings = modSettings;

        _playerData = new Dictionary<ushort, ClientPlayerData>();

        _playerManager = new PlayerManager(serverSettings, netClient, _playerData);
        _animationManager = new AnimationManager(netClient, _playerManager, serverSettings, _playerData);
        _mapManager = new MapManager(netClient, serverSettings);

        _entityManager = new EntityManager(netClient);

        _saveManager = new SaveManager(netClient, _entityManager);

        _pauseManager = new PauseManager(netClient);
        _gamePatcher = new GamePatcher(netClient, _entityManager);
        _fsmPatcher = new FsmPatcher();

        _commandManager = new ClientCommandManager();
        var eventAggregator = new EventAggregator();

        var clientApi = new ClientApi(this, _commandManager, uiManager, netClient, eventAggregator);
        _addonManager = new ClientAddonManager(clientApi, _modSettings);

        _lastPositionStopwatch = new Stopwatch();
    }

    #region Internal client-manager methods

    /// <summary>
    /// Initialize the client manager by initializing other classes and setting, hooking, or otherwise handling things
    /// that only need to be done once.
    /// </summary>
    public void Initialize(ServerManager serverManager) {
        _playerManager.Initialize();
        _animationManager.Initialize(_serverSettings);
        _mapManager.Initialize();

        _entityManager.Initialize();
        _saveManager.Initialize();

        RegisterCommands();

        _addonManager.LoadAddons();

        // Check if there is a valid authentication key and if not, generate a new one
        if (!AuthUtil.IsValidAuthKey(_modSettings.AuthKey)) {
            _modSettings.AuthKey = AuthUtil.GenerateAuthKey();
        }

        // Then authorize the key on the locally hosted server
        serverManager.AuthorizeKey(_modSettings.AuthKey!);

        // Register handlers for events from UI
        _uiManager.RequestClientConnectEvent +=
            (address, port, username, transportType, autoConnect, fallbackAddress) => {
                _autoConnect = autoConnect;
                Connect(address, port, username, transportType, fallbackAddress);
            };
        _uiManager.RequestClientDisconnectEvent += Disconnect;
        _uiManager.RequestServerStartHostEvent += (_, _, _, _, _) => { _saveManager.IsHostingServer = true; };
        _uiManager.RequestServerStopHostEvent += () => { _saveManager.IsHostingServer = false; };

        UiManager.ChatInputEvent += OnChatInput;

        _netClient.ConnectEvent += _ => _uiManager.OnSuccessfulConnect();
        _netClient.ConnectFailedEvent += OnConnectFailed;

        // Register client connect and timeout handler
        _netClient.ConnectEvent += OnClientConnect;
        _netClient.TimeoutEvent += OnTimeout;

        EventHooks.GameManagerQuitGame += () => { _modSettings.Save(); };
    }

    /// <summary>
    /// Register the hooks of the client manager and the internal instances.
    /// </summary>
    private void RegisterHooks() {
        // Have internal components register their hooks
        _playerManager.RegisterHooks();
        _animationManager.RegisterHooks();
        _mapManager.RegisterHooks();
        _pauseManager.RegisterHooks();
        _gamePatcher.RegisterHooks();
        _fsmPatcher.RegisterHooks();

        if (_fullSynchronisation) {
            _entityManager.RegisterHooks();
            _saveManager.RegisterHooks();
        }

        // Register handlers for various things
        SceneManager.activeSceneChanged += OnSceneChange;
        CustomHooks.HeroControllerStartAction += OnHeroControllerStart;

        EventHooks.HeroControllerUpdate += OnHeroControllerUpdate;

        CustomHooks.AfterEnterSceneHeroTransformed += OnEnterScene;

        EventHooks.ToolItemManagerSetEquippedCrest += OnSetEquippedCrest;
    }

    /// <summary>
    /// Deregister the hooks of the client manager and the internal instances.
    /// </summary>
    private void DeregisterHooks() {
        // Have internal components deregister their hooks
        _playerManager.DeregisterHooks();
        _animationManager.DeregisterHooks();
        _mapManager.DeregisterHooks();
        _pauseManager.DeregisterHooks();
        _gamePatcher.DeregisterHooks();
        _fsmPatcher.DeregisterHooks();

        if (_fullSynchronisation) {
            _entityManager.DeregisterHooks();
            _saveManager.DeregisterHooks();
        }

        // Deregister handlers for various things
        SceneManager.activeSceneChanged -= OnSceneChange;
        CustomHooks.HeroControllerStartAction -= OnHeroControllerStart;

        EventHooks.HeroControllerUpdate -= OnHeroControllerUpdate;

        CustomHooks.AfterEnterSceneHeroTransformed -= OnEnterScene;

        EventHooks.ToolItemManagerSetEquippedCrest -= OnSetEquippedCrest;

        // Deregister application quit handler
        // ModHooks.ApplicationQuitHook -= OnApplicationQuit;
    }

    /// <summary>
    /// Register the default client commands.
    /// </summary>
    private void RegisterCommands() {
        _commandManager.RegisterCommand(new AddonCommand(_addonManager, _netClient));
        _commandManager.RegisterCommand(new DebugCommand());
        _commandManager.RegisterCommand(new InviteCommand());
    }

    /// <summary>
    /// Register the packet handlers.
    /// </summary>
    private void RegisterPacketHandlers() {
        _packetManager.RegisterClientUpdatePacketHandler<ServerClientDisconnect>(
            ClientUpdatePacketId.ServerClientDisconnect,
            OnDisconnect
        );
        _packetManager.RegisterClientUpdatePacketHandler<PlayerConnect>(
            ClientUpdatePacketId.PlayerConnect,
            OnPlayerConnect
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerDisconnect>(
            ClientUpdatePacketId.PlayerDisconnect,
            OnPlayerDisconnect
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerEnterScene>(
            ClientUpdatePacketId.PlayerEnterScene,
            OnPlayerEnterScene
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerAlreadyInScene>(
            ClientUpdatePacketId.PlayerAlreadyInScene,
            OnPlayerAlreadyInScene
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerLeaveScene>(
            ClientUpdatePacketId.PlayerLeaveScene,
            OnPlayerLeaveScene
        );
        _packetManager.RegisterClientUpdatePacketHandler<PlayerUpdate>(
            ClientUpdatePacketId.PlayerUpdate,
            OnPlayerUpdate
        );
        _packetManager.RegisterClientUpdatePacketHandler<PlayerMapUpdate>(
            ClientUpdatePacketId.PlayerMapUpdate,
            OnPlayerMapUpdate
        );
        _packetManager.RegisterClientUpdatePacketHandler<ServerSettingsUpdate>(
            ClientUpdatePacketId.ServerSettingsUpdated,
            OnServerSettingsUpdated
        );
        _packetManager.RegisterClientUpdatePacketHandler<ChatMessage>(
            ClientUpdatePacketId.ChatMessage,
            OnChatMessage
        );
        _packetManager.RegisterClientUpdatePacketHandler<ClientPlayerSettingUpdate>(
            ClientUpdatePacketId.PlayerSetting,
            OnPlayerSettingUpdate
        );

        // Register packet handlers related to full synchronisation
        if (_fullSynchronisation) {
            _packetManager.RegisterClientUpdatePacketHandler<EntitySpawn>(
                ClientUpdatePacketId.EntitySpawn,
                OnEntitySpawn
            );
            _packetManager.RegisterClientUpdatePacketHandler<EntityUpdate>(
                ClientUpdatePacketId.EntityUpdate,
                OnEntityUpdate
            );
            _packetManager.RegisterClientUpdatePacketHandler<ReliableEntityUpdate>(
                ClientUpdatePacketId.ReliableEntityUpdate,
                OnReliableEntityUpdate
            );
            _packetManager.RegisterClientUpdatePacketHandler<HostTransfer>(
                ClientUpdatePacketId.SceneHostTransfer,
                OnSceneHostTransfer
            );
            _packetManager.RegisterClientUpdatePacketHandler<SaveUpdate>(
                ClientUpdatePacketId.SaveUpdate,
                OnSaveUpdate
            );
        }
    }

    /// <summary>
    /// De-register packet handlers.
    /// </summary>
    private void DeregisterPacketHandlers() {
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ServerClientDisconnect);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerConnect);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerDisconnect);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerEnterScene);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerAlreadyInScene);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerLeaveScene);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerUpdate);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerMapUpdate);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ServerSettingsUpdated);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ChatMessage);
        _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.PlayerSetting);

        if (_fullSynchronisation) {
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.EntitySpawn);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.EntityUpdate);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.ReliableEntityUpdate);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.SceneHostTransfer);
            _packetManager.DeregisterClientUpdatePacketHandler(ClientUpdatePacketId.SaveUpdate);
        }
    }

    /// <summary>
    /// Connect the client to the server with the given address, port, username and TransportType.
    /// </summary>
    /// <param name="address">The address of the server.</param>
    /// <param name="port">The port of the server.</param>
    /// <param name="username">The username of the client.</param>
    /// <param name="transportType">The transport type to use.</param>
    /// <param name="fallbackAddress">Optional fallback address for hole punching.</param>
    private void Connect(
        string address,
        int port,
        string username,
        TransportType transportType,
        string? fallbackAddress = null
    ) {
        // Store fallback address for potential retry on failure
        _lastFallbackAddress = fallbackAddress;
        // If we are hosting and using Steam, we need to connect to our own Steam ID
        if (_autoConnect && transportType == TransportType.Steam) {
            address = SteamUser.GetSteamID().ToString();
        }

        // Log connection details based on transport type
        if (transportType == TransportType.Steam) {
            Logger.Info($"Connecting client via Steam to {address} as {username}");
        } else {
            var fallbackString = fallbackAddress == null ? "" : $" (Fallback: {fallbackAddress})";
            Logger.Info($"Connecting client to server: {address}:{port} as {username}{fallbackString}");
        }

        // Stop existing client
        if (_netClient.IsConnected) {
            Logger.Info("Client was already connected, disconnecting first");
            Disconnect();
        }

        // Store username, so we know what to send the server if we are connected
        _username = username;

        // Create the appropriate transport
        // Create the appropriate transport
        IEncryptedTransport transport = transportType switch {
            TransportType.Udp => new UdpEncryptedTransport(),
            TransportType.Steam => new SteamEncryptedTransport(),
            TransportType.HolePunch => new HolePunchEncryptedTransport(),
            _ => throw new ArgumentOutOfRangeException(
                nameof(transportType), transportType, "Unsupported transport type"
            )
        };

        // Connect the network client
        _netClient.Connect(
            address,
            port,
            username,
            _modSettings.AuthKey!,
            _addonManager.GetNetworkedAddonData(),
            transport
        );
    }

    /// <inheritdoc />
    public void Disconnect() {
        if (_netClient.IsConnected) {
            // Send the server that we are disconnecting
            Logger.Info("Sending PlayerDisconnect packet");
            _netClient.UpdateManager.SetPlayerDisconnect();

            InternalDisconnect();
        }
    }

    /// <summary>
    /// Internal logic for disconnecting from the server.
    /// </summary>
    private void InternalDisconnect() {
        Logger.Info("Disconnecting from server");

        _autoConnect = false;

        _netClient.Disconnect();

        // Leave Steam Lobby in case we are connected
        if (SteamManager.IsInLobby) {
            Logger.Info("Leaving Steam lobby.");
            SteamManager.LeaveLobby();
        }

        // Let the player manager know we disconnected
        _playerManager.OnDisconnect();

        // Clear the player data dictionary
        Logger.Info($"Clearing {_playerData.Count} player(s) from store");
        _playerData.Clear();

        _uiManager.OnClientDisconnect();

        _addonManager.ClearNetworkedAddonIds();

        // Check whether the game is in the pause menu and reset timescale to 0 in that case
        if (UIManager.instance.uiState.Equals(UIState.PAUSED)) {
            PauseManager.SetTimeScale(0);
        }

        // Deregister the hooks and handlers
        DeregisterHooks();
        DeregisterPacketHandlers();

        try {
            DisconnectEvent?.Invoke();
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking Disconnect event:\n{e}"
            );
        }
    }

    /// <summary>
    /// Callback method for when the connection to the server fails with a given result.
    /// </summary>
    /// <param name="result">The result of the failed connection.</param>
    private void OnConnectFailed(ConnectionFailedResult result) {
        _uiManager.OnFailedConnect(result, _lastFallbackAddress);

        if (result.Reason != ConnectionFailedReason.InvalidAddons) {
            return;
        }

        // Inform the user of the correct addons that the server needs
        UiManager.InternalChatBox.AddMessage("Server requires the following addons:");

        // Keep track of addons that the client has that the server does not, by removing all addons
        // that the server reports to have
        var clientAddonData = _addonManager.GetNetworkedAddonData();
        var serverAddonData = ((ConnectionInvalidAddonsResult) result).AddonData;

        // First check for each of the addons that the server has, whether the client has them or not
        foreach (var addonData in serverAddonData) {
            var addonName = addonData.Identifier;
            var addonVersion = addonData.Version;
            var message = $"  {addonName} v{addonVersion}";

            if (_addonManager.TryGetNetworkedAddon(addonName, addonVersion, out var addon)) {
                if (addon is TogglableClientAddon { Disabled: true }) {
                    message += " (disabled)";
                } else {
                    message += " (installed)";
                }
            } else {
                message += " (missing)";
            }

            UiManager.InternalChatBox.AddMessage(message);

            clientAddonData.Remove(addonData);
        }

        // If the client has additional addons that the server does not, we list these as well
        if (clientAddonData.Count > 0) {
            UiManager.InternalChatBox.AddMessage("Incompatible client addons:");

            foreach (var addonData in clientAddonData) {
                UiManager.InternalChatBox.AddMessage($"  {addonData.Identifier} v{addonData.Version}");
            }
        }
    }

    /// <summary>
    /// Callback method for when chat is input by the local user.
    /// </summary>
    /// <param name="message">The message that was submitted by the user.</param>
    private void OnChatInput(string message) {
        if (_commandManager.ProcessCommand(message)) {
            Logger.Debug("Chat input was processed as command");
            return;
        }

        if (!_netClient.IsConnected) {
            return;
        }

        _netClient.UpdateManager.SetChatMessage(message);
    }

    /// <summary>
    /// Callback method for when the net client establishes a connection with a server.
    /// </summary>
    /// <param name="serverInfo">The server info received from the server.</param>
    private void OnClientConnect(ServerInfo serverInfo) {
        Logger.Info("Received server info from server");

        // Update the locally stored server settings
        _serverSettings.SetAllProperties(serverInfo.ServerSettingsUpdate.ServerSettings);

        // Note whether full synchronization is enabled
        _fullSynchronisation = serverInfo.FullSynchronisation;

        // Register hooks and packet handlers before we load into the game
        RegisterHooks();
        RegisterPacketHandlers();

        // Relay the addon order from the server info to the addon manager
        _addonManager.UpdateNetworkedAddonOrder(serverInfo.AddonOrder);

        if (!_autoConnect) {
            if (_fullSynchronisation) {
                // This was not an auto-connect and full synchronisation is enabled, so we set save data.
                // Otherwise, with hosting we already have the save data, or with no full synchronisation, we don't
                // need it.
                _saveManager.SetSaveWithData(serverInfo.CurrentSave);
                _uiManager.EnterGameFromMultiplayerMenu(serverInfo.CurrentSave.NewForPlayer);
            } else {
                // This was not an auto-connect and full synchronisation is disabled, so we need to prompt the user
                // with a local save file that they want to use
                _uiManager.OpenSaveSlotSelection(saveSelected => {
                        // If this callback executes, but we have not selected a save (by pressing the back button on
                        // the save selection screen, we need to disconnect from the server again, because we are not
                        // entering the world
                        if (saveSelected) {
                            _netClient.UpdateManager.AddPlayerSettingUpdate(
                                crestType: CrestTypeExt.FromInternal(PlayerData.instance.CurrentCrestID)
                            );
                            return;
                        }

                        Disconnect();
                    }
                );
            }
        } else {
            _netClient.UpdateManager.AddPlayerSettingUpdate(
                crestType: CrestTypeExt.FromInternal(PlayerData.instance.CurrentCrestID)
            );
        }

        // Fill the player data dictionary with the info from the packet
        foreach (var playerInfo in serverInfo.PlayerInfos) {
            _playerData[playerInfo.Id] = new ClientPlayerData {
                Id = playerInfo.Id,
                Username = playerInfo.Username,
                Team = playerInfo.Team,
                SkinId = playerInfo.SkinId,
                CrestType = playerInfo.CrestType
            };
        }

        // Add the username to the player if we are in-game already
        if (HeroController.instance && HeroController.instance.gameObject) {
            _playerManager.AddNameToPlayer(
                HeroController.instance.gameObject,
                _username!,
                _playerManager.LocalPlayerTeam
            );
        }

        try {
            ConnectEvent?.Invoke();
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking Connect event:\n{e}"
            );
        }
    }

    /// <summary>
    /// Callback method for when the HeroController is started so we can add the username to the player object.
    /// </summary>
    private void OnHeroControllerStart() {
        Logger.Debug($"OnHeroControllerStart called, netclient connected: {_netClient.IsConnected}");

        if (_netClient.IsConnected) {
            _playerManager.AddNameToPlayer(
                HeroController.instance.gameObject,
                _username!,
                _playerManager.LocalPlayerTeam
            );
        }
    }

    /// <summary>
    /// Callback method for when we receive a server disconnect.
    /// </summary>
    private void OnDisconnect(ServerClientDisconnect disconnect) {
        Logger.Info($"Received ServerClientDisconnect, reason: {disconnect.Reason}");

        switch (disconnect.Reason) {
            case DisconnectReason.Banned:
                UiManager.InternalChatBox.AddMessage("You are banned from the server");
                break;
            case DisconnectReason.Kicked:
                UiManager.InternalChatBox.AddMessage("You are kicked from the server");
                break;
            case DisconnectReason.Shutdown:
                UiManager.InternalChatBox.AddMessage("You are disconnected from the server (server is shutting down)");
                break;
            case DisconnectReason.SaveCopy:
                UiManager.InternalChatBox.AddMessage(
                    "Disconnected from the server (save data copied, please reconnect)"
                );
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }

        _uiManager.ReturnToMainMenuFromGame();

        // Disconnect without sending the server that we disconnect, because the server knows that already
        InternalDisconnect();
    }

    /// <summary>
    /// Callback method for when a player connects to the server.
    /// </summary>
    /// <param name="playerConnect">The PlayerConnect packet data.</param>
    private void OnPlayerConnect(PlayerConnect playerConnect) {
        Logger.Info($"Received PlayerConnect data for ID: {playerConnect.Id}");

        var playerData = new ClientPlayerData {
            Id = playerConnect.Id,
            Username = playerConnect.Username,
        };
        _playerData[playerConnect.Id] = playerData;

        UiManager.InternalChatBox.AddMessage($"Player '{playerConnect.Username}' connected to the server");

        try {
            PlayerConnectEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerConnect event:\n{e}"
            );
        }
    }

    /// <summary>
    /// Callback method for when a player disconnects from the server.
    /// </summary>
    /// <param name="playerDisconnect">The ClientPlayerDisconnect packet data.</param>
    private void OnPlayerDisconnect(ClientPlayerDisconnect playerDisconnect) {
        var id = playerDisconnect.Id;
        var username = playerDisconnect.Username;

        Logger.Info($"Received PlayerDisconnect data for ID: {id}, timed out: {playerDisconnect.TimedOut}");

        // Instruct the player manager to recycle the player object
        _playerManager.RecyclePlayer(id);

        // Destroy map icon
        _mapManager.RemoveEntryForPlayer(id);

        // Store a reference of the player data before removing it to pass to the API event
        // TODO: out var playerData might be null here, check before passing to event (currently, event parameter has
        // null-forgiving operator
        _playerData.TryGetValue(id, out var playerData);
        
        // Tell the animation manager that the player left the scene (because they disconnected)
        if (playerData != null) {
            _animationManager.OnPlayerLeaveScene(playerData);
        }

        // Clear the player from the player data mapping
        _playerData.Remove(id);

        UiManager.InternalChatBox.AddMessage(
            playerDisconnect.TimedOut
                ? $"Player '{username}' timed out"
                : $"Player '{username}' disconnected from the server"
        );

        try {
            PlayerDisconnectEvent?.Invoke(playerData!);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerDisconnect event:\n{e}"
            );
        }
    }

    /// <summary>
    /// Callback method for when we receive that a player is already in the scene we are entering.
    /// </summary>
    /// <param name="alreadyInScene">The ClientPlayerAlreadyInScene packet data.</param>
    private void OnPlayerAlreadyInScene(ClientPlayerAlreadyInScene alreadyInScene) {
        Logger.Info("Received AlreadyInScene packet");

        foreach (var playerEnterScene in alreadyInScene.PlayerEnterSceneList) {
            Logger.Info($"Updating already in scene player with ID: {playerEnterScene.Id}");
            OnPlayerEnterScene(playerEnterScene);
        }

        if (_fullSynchronisation) {
            if (alreadyInScene.SceneHost) {
                // Notify the entity manager that we are scene host
                _entityManager.InitializeSceneHost(alreadyInScene.SceneHostEpoch);
            } else {
                // Notify the entity manager that we are scene client (non-host)
                _entityManager.InitializeSceneClient(alreadyInScene.SceneHostEpoch);
            }

            foreach (var entitySpawn in alreadyInScene.EntitySpawnList) {
                Logger.Info(
                    $"Updating already in scene spawned entity with ID: {entitySpawn.Id}, types: {entitySpawn.SpawningType}, {entitySpawn.SpawnedType}"
                );
                _entityManager.SpawnEntity(entitySpawn.Id, entitySpawn.SpawningType, entitySpawn.SpawnedType);
            }

            foreach (var entityUpdate in alreadyInScene.EntityUpdateList) {
                Logger.Info($"Updating already in scene entity with ID: {entityUpdate.Id}");
                if (_entityManager.HandleEntityUpdate(entityUpdate, true)) {
                    ObjectPool<EntityUpdate>.Return(entityUpdate);
                }
            }

            foreach (var entityUpdate in alreadyInScene.ReliableEntityUpdateList) {
                Logger.Info($"Updating already in scene reliable entity data with ID: {entityUpdate.Id}");
                if (_entityManager.HandleReliableEntityUpdate(entityUpdate, true)) {
                    ObjectPool<ReliableEntityUpdate>.Return(entityUpdate);
                }
            }

            // Whether there were players in the scene or not, we have now determined whether
            // we are the scene host
            _sceneHostDetermined = true;
        }
    }

    /// <summary>
    /// Callback method for when another player enters our scene.
    /// </summary>
    /// <param name="enterSceneData">The ClientPlayerEnterScene packet data.</param>
    private void OnPlayerEnterScene(ClientPlayerEnterScene enterSceneData) {
        // Read ID from player data
        var id = enterSceneData.Id;

        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Warn($"Could not find player data for player '{id}' entering scene");
            return;
        }

        Logger.Info($"Player {id} entered scene");

        playerData.IsInLocalScene = true;

        _playerManager.SpawnPlayer(
            playerData,
            enterSceneData.Position,
            enterSceneData.Scale
        );
        _animationManager.UpdatePlayerAnimation(id, enterSceneData.AnimationClipId, 0, playerData.CrestType);

        try {
            PlayerEnterSceneEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerEnterScene event:\n{e}"
            );
        }
    }

    /// <summary>
    /// Callback method for when a player leaves our scene.
    /// </summary>
    /// <param name="data">The client player leave scene packet data.</param>
    private void OnPlayerLeaveScene(ClientPlayerLeaveScene data) {
        var id = data.Id;

        Logger.Info($"Player {id} left scene");

        if (!_playerData.TryGetValue(id, out var playerData)) {
            Logger.Info($"Could not find player data for player with ID {id}");
            return;
        }

        if (SceneManager.GetActiveScene().name != data.SceneName) {
            Logger.Info($"Player is leaving other scene than we are currently in ({data.SceneName}), ignoring");
            return;
        }

        // Tell the animation manager that the player left the scene
        _animationManager.OnPlayerLeaveScene(playerData);

        // Recycle corresponding player
        _playerManager.RecyclePlayer(id);

        playerData.IsInLocalScene = false;
        if (playerData.PlayerObject) {
            foreach (Transform child in playerData.PlayerObject.transform) {
                foreach (Transform grandChild in child) {
                    Object.Destroy(grandChild.gameObject);
                }
            }
        }

        try {
            PlayerLeaveSceneEvent?.Invoke(playerData);
        } catch (Exception e) {
            Logger.Warn(
                $"Exception thrown while invoking PlayerLeaveScene event:\n{e}"
            );
        }
    }

    /// <summary>
    /// Callback method for when a player update is received.
    /// </summary>
    /// <param name="playerUpdate">The PlayerUpdate packet data.</param>
    private void OnPlayerUpdate(PlayerUpdate playerUpdate) {
        // Update the values of the player objects in the packet
        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Position)) {
            _playerManager.UpdatePosition(playerUpdate.Id, playerUpdate.Position);
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Scale)) {
            _playerManager.UpdateScale(playerUpdate.Id, playerUpdate.Scale);
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.MapPosition)) {
            _mapManager.UpdatePlayerIcon(playerUpdate.Id, playerUpdate.MapPosition);
        }

        if (playerUpdate.UpdateTypes.Contains(PlayerUpdateType.Animation)) {
            foreach (var animationInfo in playerUpdate.AnimationInfos) {
                _animationManager.OnPlayerAnimationUpdate(
                    playerUpdate.Id,
                    animationInfo.ClipId,
                    animationInfo.Frame,
                    animationInfo.EffectInfo
                );
            }
        }
    }

    /// <summary>
    /// Callback method for when a player's map icon updates.
    /// </summary>
    /// <param name="playerMapUpdate">The PlayerMapUpdate packet data.</param>
    private void OnPlayerMapUpdate(PlayerMapUpdate playerMapUpdate) {
        _mapManager.UpdatePlayerHasIcon(playerMapUpdate.Id, playerMapUpdate.HasIcon);
    }

    /// <summary>
    /// Callback method for when an entity spawn is received.
    /// </summary>
    /// <param name="entitySpawn">The EntitySpawn packet data.</param>
    private void OnEntitySpawn(EntitySpawn entitySpawn) {
        if (!_fullSynchronisation) {
            return;
        }

        _entityManager.SpawnEntity(entitySpawn.Id, entitySpawn.SpawningType, entitySpawn.SpawnedType);
    }

    /// <summary>
    /// Callback method for when an entity update is received.
    /// </summary>
    /// <param name="entityUpdate">The EntityUpdate packet data.</param>
    private void OnEntityUpdate(EntityUpdate entityUpdate) {
        if (!_fullSynchronisation) {
            return;
        }

        // We only propagate entity updates to the entity manager if we have determined the scene host
        if (!_sceneHostDetermined) {
            return;
        }

        if (_entityManager.HandleEntityUpdate(entityUpdate)) {
            ObjectPool<EntityUpdate>.Return(entityUpdate);
        }
    }

    /// <summary>
    /// Callback method for when a reliable entity update is received.
    /// </summary>
    /// <param name="entityUpdate">The ReliableEntityUpdate packet data.</param>
    private void OnReliableEntityUpdate(ReliableEntityUpdate entityUpdate) {
        if (!_fullSynchronisation) {
            return;
        }

        // We only propagate entity updates to the entity manager if we have determined the scene host
        if (!_sceneHostDetermined) {
            return;
        }

        if (_entityManager.HandleReliableEntityUpdate(entityUpdate)) {
            ObjectPool<ReliableEntityUpdate>.Return(entityUpdate);
        }
    }

    /// <summary>
    /// Callback method for when a host transfer is received.
    /// </summary>
    /// <param name="hostTransfer">The HostTransfer packet data.</param>
    private void OnSceneHostTransfer(HostTransfer hostTransfer) {
        if (!_fullSynchronisation) {
            return;
        }

        Logger.Info(
            $"Received scene host transfer for scene: {hostTransfer.SceneName} (demote: {hostTransfer.Demote})"
        );

        var currentScene = SceneManager.GetActiveScene().name;
        if (currentScene != hostTransfer.SceneName) {
            Logger.Info($"  Current scene ({currentScene}) does not match scene for host transfer, ignoring");
            return;
        }

        if (hostTransfer.Demote) {
            _entityManager.InitializeSceneClient(hostTransfer.SceneHostEpoch);
        } else {
            _entityManager.BecomeSceneHost(hostTransfer.SceneHostEpoch);
        }
    }

    /// <summary>
    /// Callback method for when the server settings are updated by the server.
    /// </summary>
    /// <param name="update">The <see cref="ServerSettingsUpdate"/> packet data.</param>
    private void OnServerSettingsUpdated(ServerSettingsUpdate update) {
        var displayNamesChanged = false;
        var alwaysShowMapChanged = false;
        var onlyCompassChanged = false;
        var teamsChanged = false;
        var allowSkinsChanged = false;

        var newServerSettings = update.ServerSettings;

        // Check whether the PvP state changed
        if (_serverSettings.IsPvpEnabled != newServerSettings.IsPvpEnabled) {
            var message = $"PvP is now {(newServerSettings.IsPvpEnabled ? "enabled" : "disabled")}";

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether the always show map icons state changed
        if (_serverSettings.AlwaysShowMapIcons != newServerSettings.AlwaysShowMapIcons) {
            alwaysShowMapChanged = true;

            var message =
                $"Map icons are now{(newServerSettings.AlwaysShowMapIcons ? "" : " not")} always visible";

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether the wayward compass broadcast state changed
        if (_serverSettings.OnlyBroadcastMapIconWithCompass !=
            newServerSettings.OnlyBroadcastMapIconWithCompass) {
            onlyCompassChanged = true;

            var message =
                $"Map icons are {(newServerSettings.OnlyBroadcastMapIconWithCompass ? "now only" : "not")} broadcast when wearing the Wayward Compass charm";

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether the display names setting changed
        if (_serverSettings.DisplayNames != newServerSettings.DisplayNames) {
            displayNamesChanged = true;

            var message = $"Names are {(newServerSettings.DisplayNames ? "now" : "no longer")} displayed";

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether the teams enabled setting changed
        if (_serverSettings.TeamsEnabled != newServerSettings.TeamsEnabled) {
            teamsChanged = true;

            var message = $"Teams are {(newServerSettings.TeamsEnabled ? "now" : "no longer")} enabled";

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Check whether allow skins setting changed
        if (_serverSettings.AllowSkins != newServerSettings.AllowSkins) {
            allowSkinsChanged = true;

            var message = $"Skins are {(newServerSettings.AllowSkins ? "now" : "no longer")} enabled";

            UiManager.InternalChatBox.AddMessage(message);
            Logger.Info(message);
        }

        // Update the settings so callbacks can read updated values
        _serverSettings.SetAllProperties(newServerSettings);

        // Only update the player manager if the either PvP or body damage have been changed
        if (displayNamesChanged) {
            _playerManager.OnServerSettingsUpdated(displayNamesChanged);
        }

        if (alwaysShowMapChanged || onlyCompassChanged) {
            if (_serverSettings is { AlwaysShowMapIcons: false, OnlyBroadcastMapIconWithCompass: false }) {
                _mapManager.RemoveAllIcons();
            }
        }

        // If the teams setting changed, we invoke the registered event handler if they exist
        if (teamsChanged) {
            // If the team setting was disabled, we reset all teams and call the event
            if (!_serverSettings.TeamsEnabled) {
                _playerManager.ResetAllTeams();
            }

            // _uiManager.OnTeamSettingChange();
        }

        // If the allow skins setting changed, and it is no longer allowed, we reset all existing skins and call the
        // event
        if (allowSkinsChanged && !_serverSettings.AllowSkins) {
            _playerManager.ResetAllPlayerSkins();
        }
    }

    /// <summary>
    /// Callback method for when the Unity scene changes.
    /// </summary>
    /// <param name="oldScene">The old scene instance.</param>
    /// <param name="newScene">The new scene instance.</param>
    private void OnSceneChange(Scene oldScene, Scene newScene) {
        Logger.Info($"Scene changed from {oldScene.name} to {newScene.name}");
        Logger.Debug($"  Current scene: {SceneManager.GetActiveScene().name}");

        // Always recycle existing players, because we changed scenes
        _playerManager.RecycleAllPlayers();

        // For each known player set that they are not in our scene anymore
        foreach (var playerData in _playerData.Values) {
            playerData.IsInLocalScene = false;
        }

        // If we are not connected, there is nothing to send to
        if (!_netClient.IsConnected) {
            return;
        }

        // Reset the status of whether we determined the scene host or not
        _sceneHostDetermined = false;

        // If the old scene is a gameplay scene, we need to notify the server that we left
        if (!SceneUtil.IsNonGameplayScene(oldScene.name) && oldScene.name == _lastScene) {
            Logger.Debug("Left scene, sending to server");
            _netClient.UpdateManager.SetLeftScene(oldScene.name);
        }
    }

    /// <summary>
    /// Callback method on the HeroController#Update method.
    /// </summary>
    /// <param name="self">The HeroController instance.</param>
    private void OnHeroControllerUpdate(HeroController self) {
        // Ignore player position updates on non-gameplay scenes
        var currentSceneName = SceneUtil.GetCurrentSceneName();
        if (SceneUtil.IsNonGameplayScene(currentSceneName)) {
            return;
        }

        // If we are not connected, there is nothing to send to
        if (!_netClient.IsConnected) {
            return;
        }

        var heroTransform = HeroController.instance.transform;

        // For position updating, we use a stopwatch to check whether the latest update wasn't too soon ago.
        // Because each update of the player position in a packet needs to acquire the packet lock, which without
        // this rate-limit might happen every frame
        if (!_lastPositionStopwatch.IsRunning) {
            _lastPositionStopwatch.Start();
        }

        // Update rate of 60 Hz
        const int updateRate = 1000 / 60;
        if (_lastPositionStopwatch.ElapsedMilliseconds > updateRate) {
            var newPosition = heroTransform.position;

            // If the position changed since last check
            if (newPosition != _lastPosition) {
                // Update the last position, since it changed
                _lastPosition = newPosition;
                // Restart the stopwatch
                _lastPositionStopwatch.Restart();
                _stopPositionSent = false;

                _netClient.UpdateManager.UpdatePlayerPosition(new Vector2(newPosition.x, newPosition.y));
            } else if (!_stopPositionSent) {
                // Send the unchanged position once more, a send interval after the last move so it lands in a later
                // packet. Other clients then see the player stopped and stop predicting its movement right away
                _stopPositionSent = true;

                _netClient.UpdateManager.UpdatePlayerPosition(new Vector2(newPosition.x, newPosition.y));
            }
        }

        var newScale = heroTransform.localScale;
        // If the scale changed since last check
        if (newScale != _lastScale) {
            _netClient.UpdateManager.UpdatePlayerScale(newScale.x > 0);

            // Update the last scale, since it changed
            _lastScale = newScale;
        }
    }

    /// <summary>
    /// Callback method for the local player enters a scene. Used to network to the server that a scene is entered.
    /// </summary>
    private void OnEnterScene() {
        var sceneName = SceneManager.GetActiveScene().name;

        Logger.Debug($"OnEnterScene, scene: {sceneName}");

        _lastScene = sceneName;

        // Set some default values for the packet variables in case we don't have a HeroController instance
        // This might happen when we are in a non-gameplay scene without the knight
        var position = Vector2.Zero;
        var scale = Vector3.zero;
        ushort animationClipId = 0;

        // If we do have a HeroController instance, use its values
        if (HeroController.instance) {
            var transform = HeroController.instance.transform;
            var transformPos = transform.position;

            position = new Math_Vector2(transformPos.x, transformPos.y);
            scale = transform.localScale;
            animationClipId = (ushort) AnimationManager.GetCurrentAnimationClip();
        }

        Logger.Debug($"Sending EnterScene packet");

        _netClient.UpdateManager.SetEnterSceneData(
            SceneUtil.GetCurrentSceneName(),
            position,
            scale.x > 0,
            animationClipId
        );
    }

    /// <summary>
    /// Callback method for when a chat message is received.
    /// </summary>
    /// <param name="chatMessage">The ChatMessage packet data.</param>
    private void OnChatMessage(ChatMessage chatMessage) {
        // Convert &-codes to Unity Rich Text so the client renders colors/bold/italic.
        UiManager.InternalChatBox.AddMessage(ColorCodeParser.ParseToUnityRichText(chatMessage.Message));
    }

    /// <summary>
    /// Callback method for when a player setting update is received.
    /// </summary>
    /// <param name="settingUpdate">The <see cref="ClientPlayerSettingUpdate"/> packet data.</param>
    private void OnPlayerSettingUpdate(ClientPlayerSettingUpdate settingUpdate) {
        if (settingUpdate.UpdateTypes.Contains(PlayerSettingUpdateType.Team)) {
            if (settingUpdate.Self) {
                _playerManager.OnPlayerTeamUpdate(true, settingUpdate.Team);
            } else {
                _playerManager.OnPlayerTeamUpdate(false, settingUpdate.Team, settingUpdate.Id);
            }
        }

        if (settingUpdate.UpdateTypes.Contains(PlayerSettingUpdateType.Skin)) {
            if (settingUpdate.Self) {
                _playerManager.OnPlayerSkinUpdate(true, settingUpdate.SkinId);
            } else {
                _playerManager.OnPlayerSkinUpdate(false, settingUpdate.SkinId, settingUpdate.Id);
            }
        }

        if (settingUpdate.UpdateTypes.Contains(PlayerSettingUpdateType.Crest)) {
            if (!_playerData.TryGetValue(settingUpdate.Id, out var playerData)) {
                Logger.Warn($"Received crest update, but player with ID: {settingUpdate.Id} is not in local mapping");
            } else {
                Logger.Info($"Received crest update for player: {settingUpdate.Id}, {settingUpdate.CrestType}");
                playerData.CrestType = settingUpdate.CrestType;
            }
        }
    }

    /// <summary>
    /// Callback method for when a save update is received.
    /// </summary>
    /// <param name="saveUpdate">The SaveUpdate packet data.</param>
    private void OnSaveUpdate(SaveUpdate saveUpdate) {
        if (!_fullSynchronisation) {
            return;
        }

        _saveManager.UpdateSaveWithData(saveUpdate);
    }

    /// <summary>
    /// Callback method for when the net client is timed out.
    /// </summary>
    private void OnTimeout() {
        if (!_netClient.IsConnected) {
            return;
        }

        Logger.Info("Connection to server timed out, moving to main menu");

        _uiManager.ReturnToMainMenuFromGame();

        UiManager.InternalChatBox.AddMessage("You are disconnected from the server (server timed out)");

        Disconnect();
    }

    /// <summary>
    /// Callback method for when the equipped crest is changed. Used to network the new crest to the server.
    /// </summary>
    /// <param name="orig">The original method as an action.</param>
    /// <param name="crestId">The new crest ID as a string.</param>
    private void OnSetEquippedCrest(Action<string> orig, string crestId) {
        if (!_netClient.IsConnected) {
            orig(crestId);
            return;
        }

        // Store the currently used crest ID before the original method is executed
        var currentCrestId = PlayerData.instance.CurrentCrestID;

        // Execute original method
        orig(crestId);

        // If the crest ID is the same as the one we had equipped, we don't need to network anything to the server
        if (currentCrestId == crestId) {
            return;
        }

        Logger.Info($"Player's Crest has changed from '{currentCrestId}' to '{crestId}', networking to server");

        var crestType = CrestTypeExt.FromInternal(crestId);
        _netClient.UpdateManager.AddPlayerSettingUpdate(crestType: crestType);
    }

    #endregion

    #region IClientManager methods

    /// <inheritdoc />
    public IClientPlayer? GetPlayer(ushort id) {
        return TryGetPlayer(id, out var player) ? player : null;
    }

    /// <inheritdoc />
    public bool TryGetPlayer(ushort id, out IClientPlayer? player) {
        var found = _playerData.TryGetValue(id, out var playerData);
        player = playerData;

        return found;
    }

    #endregion
}
