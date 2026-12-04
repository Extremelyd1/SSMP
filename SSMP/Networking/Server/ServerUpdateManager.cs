using System;
using System.Collections.Generic;
using SSMP.Game;
using SSMP.Game.Settings;
using SSMP.Internals;
using SSMP.Math;
using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Data;
using SSMP.Networking.Packet.Update;
using SSMP.Networking.Update;

namespace SSMP.Networking.Server;

/// <summary>
/// Specialization of <see cref="UpdateManager{TOutgoing,TPacketId}"/> for server to client packet sending.
/// </summary>
internal class ServerUpdateManager : UpdateManager<ClientUpdatePacket, ClientUpdatePacketId> {
    /// <inheritdoc />
    protected override ClientUpdatePacketId SliceId => ClientUpdatePacketId.Slice;

    /// <inheritdoc />
    protected override ClientUpdatePacketId SliceAckId => ClientUpdatePacketId.SliceAck;

    /// <inheritdoc />
    protected override ClientUpdatePacketId EntitySpawnId => ClientUpdatePacketId.EntitySpawn;

    /// <inheritdoc />
    protected override ClientUpdatePacketId EntityUpdateId => ClientUpdatePacketId.EntityUpdate;

    /// <inheritdoc />
    protected override ClientUpdatePacketId ReliableEntityUpdateId => ClientUpdatePacketId.ReliableEntityUpdate;

    /// <inheritdoc />
    protected override ClientUpdatePacketId SaveUpdateId => ClientUpdatePacketId.SaveUpdate;

    /// <summary>
    /// Find or create a packet data instance in the current packet that matches the given ID of a client.
    /// </summary>
    /// <param name="id">The ID of the client in the generic client data.</param>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <typeparam name="T">The type of the generic client packet data.</typeparam>
    /// <returns>An instance of the packet data in the packet.</returns>
    private T FindOrCreatePacketData<T>(ushort id, ClientUpdatePacketId packetId) where T : GenericClientData, new() {
        var packetDataCollection = GetOrCreateCollection<T>(packetId);

        var dataInstances = packetDataCollection.DataInstances;
        for (var i = 0; i < dataInstances.Count; i++) {
            var existingData = (T) dataInstances[i];
            if (existingData.Id == id) {
                return existingData;
            }
        }

        var packetData = new T { Id = id };
        dataInstances.Add(packetData);

        return packetData;
    }

    /// <summary>
    /// Find or create a packet data instance in the current packet that matches a function.
    /// </summary>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <param name="findFunc">The function to match the packet data.</param>
    /// <param name="constructFunc">The function to construct the packet data if it does not exist.</param>
    /// <typeparam name="T">The type of the generic client packet data.</typeparam>
    /// <returns>An instance of the packet data in the packet.</returns>
    private T FindOrCreatePacketData<T>(
        ClientUpdatePacketId packetId,
        Func<T, bool> findFunc,
        Func<T> constructFunc
    ) where T : IPacketData, new() {
        var packetDataCollection = GetOrCreateCollection<T>(packetId);

        // Search for existing packet data
        var dataInstances = packetDataCollection.DataInstances;
        for (var i = 0; i < dataInstances.Count; i++) {
            var existingData = (T) dataInstances[i];
            if (findFunc(existingData)) {
                return existingData;
            }
        }

        // Create and add new packet data
        var packetData = constructFunc();
        packetDataCollection.DataInstances.Add(packetData);

        return packetData;
    }

    /// <summary>
    /// Add player connect data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player connecting.</param>
    /// <param name="username">The username of the player connecting.</param>
    public void AddPlayerConnectData(ushort id, string username) {
        lock (Lock) {
            var playerConnect = FindOrCreatePacketData<PlayerConnect>(id, ClientUpdatePacketId.PlayerConnect);
            playerConnect.Username = username;
        }
    }

    /// <summary>
    /// Add player disconnect data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player disconnecting.</param>
    /// <param name="username">The username of the player disconnecting.</param>
    /// <param name="timedOut">Whether the player timed out or disconnected normally.</param>
    public void AddPlayerDisconnectData(ushort id, string username, bool timedOut = false) {
        lock (Lock) {
            var playerDisconnect =
                FindOrCreatePacketData<ClientPlayerDisconnect>(id, ClientUpdatePacketId.PlayerDisconnect);
            playerDisconnect.Username = username;
            playerDisconnect.TimedOut = timedOut;
        }
    }

    /// <summary>
    /// Add player enter scene data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="position">The position of the player.</param>
    /// <param name="scale">The scale of the player.</param>
    /// <param name="animationClipId">The ID of the animation clip of the player.</param>
    public void AddPlayerEnterSceneData(
        ushort id,
        Vector2 position,
        bool scale,
        ushort animationClipId
    ) {
        lock (Lock) {
            var playerEnterScene =
                FindOrCreatePacketData<ClientPlayerEnterScene>(id, ClientUpdatePacketId.PlayerEnterScene);
            playerEnterScene.Position = position;
            playerEnterScene.Scale = scale;
            playerEnterScene.AnimationClipId = animationClipId;
        }
    }

    /// <summary>
    /// Add player already in scene data to the current packet.
    /// </summary>
    /// <param name="playerEnterSceneList">An enumerable of ClientPlayerEnterScene instances to add.</param>
    /// <param name="entitySpawnList">An enumerable of EntitySpawn instances to add.</param>
    /// <param name="entityUpdateList">An enumerable of EntityUpdate instances to add.</param>
    /// <param name="reliableEntityUpdateList">An enumerable of ReliableEntityUpdate instances to add.</param>
    /// <param name="sceneHost">Whether the player is the scene host.</param>
    /// <param name="sceneHostEpoch">The current scene host epoch.</param>
    public void AddPlayerAlreadyInSceneData(
        IEnumerable<ClientPlayerEnterScene> playerEnterSceneList,
        IEnumerable<EntitySpawn> entitySpawnList,
        IEnumerable<EntityUpdate> entityUpdateList,
        IEnumerable<ReliableEntityUpdate> reliableEntityUpdateList,
        bool sceneHost,
        uint sceneHostEpoch
    ) {
        var alreadyInScene = new ClientPlayerAlreadyInScene {
            SceneHost = sceneHost,
            SceneHostEpoch = sceneHostEpoch
        };
        alreadyInScene.PlayerEnterSceneList.AddRange(playerEnterSceneList);
        alreadyInScene.EntitySpawnList.AddRange(entitySpawnList);
        alreadyInScene.EntityUpdateList.AddRange(entityUpdateList);
        alreadyInScene.ReliableEntityUpdateList.AddRange(reliableEntityUpdateList);

        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.PlayerAlreadyInScene, alreadyInScene);
        }
    }

    /// <summary>
    /// Add player leave scene data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player that left the scene.</param>
    /// <param name="sceneName">The name of the scene that the player left.</param>
    public void AddPlayerLeaveSceneData(ushort id, string sceneName) {
        lock (Lock) {
            var playerLeaveScene =
                FindOrCreatePacketData<ClientPlayerLeaveScene>(id, ClientUpdatePacketId.PlayerLeaveScene);
            playerLeaveScene.SceneName = sceneName;
        }
    }

    /// <summary>
    /// Update a player's position in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="position">The position of the player.</param>
    public void UpdatePlayerPosition(ushort id, Vector2 position) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Position);
            playerUpdate.Position = position;
        }
    }

    /// <summary>
    /// Update a player's scale in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="scale">The scale of the player.</param>
    public void UpdatePlayerScale(ushort id, bool scale) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Scale);
            playerUpdate.Scale = scale;
        }
    }

    /// <summary>
    /// Update a player's map position in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="mapPosition">The map position of the player.</param>
    public void UpdatePlayerMapPosition(ushort id, Vector2 mapPosition) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.MapPosition);
            playerUpdate.MapPosition = mapPosition;
        }
    }

    /// <summary>
    /// Update whether the player has a map icon.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="hasIcon">Whether the player has a map icon.</param>
    public void UpdatePlayerMapIcon(ushort id, bool hasIcon) {
        lock (Lock) {
            var playerMapUpdate = FindOrCreatePacketData<PlayerMapUpdate>(id, ClientUpdatePacketId.PlayerMapUpdate);
            playerMapUpdate.HasIcon = hasIcon;
        }
    }

    /// <summary>
    /// Update a player's animation in the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="clipId">The ID of the animation clip.</param>
    /// <param name="frame">The frame of the animation.</param>
    /// <param name="effectInfo">Byte array containing effect info.</param>
    public void UpdatePlayerAnimation(ushort id, ushort clipId, byte frame, byte[]? effectInfo) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePacketData<PlayerUpdate>(id, ClientUpdatePacketId.PlayerUpdate);
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Animation);
            playerUpdate.AnimationInfos.Add(
                new AnimationInfo {
                    ClipId = clipId,
                    Frame = frame,
                    EffectInfo = effectInfo
                }
            );
        }
    }

    /// <summary>
    /// Add data to an entity's update in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="data">The list of entity network data to add.</param>
    public void AddEntityData(ushort entityId, List<EntityNetworkData> data) {
        lock (Lock) {
            var entityUpdate =
                FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId, ReliableEntityUpdateId);
            entityUpdate.UpdateTypes.Add(EntityUpdateType.Data);

            foreach (var entityNetworkData in data) {
                entityUpdate.GenericData.Add(entityNetworkData.Clone());
            }
        }
    }

    /// <summary>
    /// Set that the receiving player should become scene host of their current scene.
    /// </summary>
    /// <param name="sceneName">The name of the scene in which the player becomes scene host.</param>
    /// <param name="sceneHostEpoch">The scene-host epoch assigned by the server.</param>
    /// <param name="demote">If true, demotes the player from scene host to client.</param>
    public void SetSceneHostTransfer(string sceneName, uint sceneHostEpoch, bool demote = false) {
        var hostTransfer = new HostTransfer { SceneName = sceneName, Demote = demote, SceneHostEpoch = sceneHostEpoch };

        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ClientUpdatePacketId.SceneHostTransfer, hostTransfer);
        }
    }

    /// <summary>
    /// Add player death data to the current packet.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    public void AddPlayerDeathData(ushort id) {
        lock (Lock) {
            FindOrCreatePacketData<GenericClientData>(id, ClientUpdatePacketId.PlayerDeath);
        }
    }

    /// <summary>
    /// Add a player setting update to the current packet for the receiving player.
    /// </summary>
    /// <param name="team">An optional team, if the player's team changed, or null if no such team was supplied.
    /// </param>
    /// <param name="skinId">An optional byte for the ID of the skin, if the player's skin changed, or null if no skin
    /// ID was supplied.</param>
    public void AddPlayerSettingUpdateData(Team? team = null, byte? skinId = null) {
        if (!team.HasValue && !skinId.HasValue) {
            return;
        }

        lock (Lock) {
            var playerSettingUpdate = FindOrCreatePacketData(
                ClientUpdatePacketId.PlayerSetting,
                packetData => packetData.Self,
                () => new ClientPlayerSettingUpdate { Self = true }
            );

            if (team.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Team);
                playerSettingUpdate.Team = team.Value;
            }

            if (skinId.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Skin);
                playerSettingUpdate.SkinId = skinId.Value;
            }
        }
    }

    /// <summary>
    /// Add a player setting update to the current packet for another player.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="team">An optional team, if the player's team changed, or null if no such team was supplied.
    /// </param>
    /// <param name="skinId">An optional byte for the ID of the skin, if the player's skin changed, or null if no such
    /// ID was supplied.</param>
    /// <param name="crestType">The type of crest that the player has switched to.</param>
    public void AddOtherPlayerSettingUpdateData(
        ushort id,
        Team? team = null,
        byte? skinId = null,
        CrestType? crestType = null
    ) {
        if (!team.HasValue && !skinId.HasValue && !crestType.HasValue) {
            return;
        }

        lock (Lock) {
            var playerSettingUpdate = FindOrCreatePacketData(
                ClientUpdatePacketId.PlayerSetting,
                packetData => packetData.Id == id && !packetData.Self,
                () => new ClientPlayerSettingUpdate { Id = id }
            );

            if (team.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Team);
                playerSettingUpdate.Team = team.Value;
            }

            if (skinId.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Skin);
                playerSettingUpdate.SkinId = skinId.Value;
            }

            if (crestType.HasValue) {
                playerSettingUpdate.UpdateTypes.Add(PlayerSettingUpdateType.Crest);
                playerSettingUpdate.CrestType = crestType.Value;
            }
        }
    }

    /// <summary>
    /// Update the server settings in the current packet.
    /// </summary>
    /// <param name="serverSettings">The ServerSettings instance.</param>
    public void UpdateServerSettings(ServerSettings serverSettings) {
        SetServerSettingsData(ClientUpdatePacketId.ServerSettingsUpdated, serverSettings);
    }

    /// <summary>
    /// Set that the client is disconnected from the server with the given reason.
    /// </summary>
    /// <param name="reason">The reason for the disconnect.</param>
    public void SetDisconnect(DisconnectReason reason) {
        var serverClientDisconnect = new ServerClientDisconnect { Reason = reason };

        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(
                ClientUpdatePacketId.ServerClientDisconnect,
                serverClientDisconnect
            );
        }
    }

    /// <summary>
    /// Add a chat message to the current packet.
    /// </summary>
    /// <param name="message">The string message.</param>
    public void AddChatMessage(string message) {
        lock (Lock) {
            var packetDataCollection = GetOrCreateCollection<ChatMessage>(ClientUpdatePacketId.ChatMessage);
            packetDataCollection.DataInstances.Add(new ChatMessage { Message = message });
        }
    }
}
