using System.Collections.Generic;
using SSMP.Animation;
using SSMP.Game;
using SSMP.Game.Settings;
using SSMP.Internals;
using SSMP.Math;
using SSMP.Networking.Packet.Data;
using SSMP.Networking.Packet.Update;
using SSMP.Networking.Update;

namespace SSMP.Networking.Client;

/// <summary>
/// Specialization of <see cref="UpdateManager{TOutgoing,TPacketId}"/> for client to server packet sending.
/// </summary>
internal class ClientUpdateManager : UpdateManager<ServerUpdatePacket, ServerUpdatePacketId> {
    /// <summary>
    /// Chat messages that are waiting for a packet. A packet carries a single chat message, so messages set within
    /// the same tick are spread over following packets instead of overwriting each other.
    /// </summary>
    private readonly Queue<string> _pendingChatMessages = new();

    /// <inheritdoc />
    protected override ServerUpdatePacketId SliceId => ServerUpdatePacketId.Slice;

    /// <inheritdoc />
    protected override ServerUpdatePacketId SliceAckId => ServerUpdatePacketId.SliceAck;

    /// <inheritdoc />
    protected override ServerUpdatePacketId EntitySpawnId => ServerUpdatePacketId.EntitySpawn;

    /// <inheritdoc />
    protected override ServerUpdatePacketId EntityUpdateId => ServerUpdatePacketId.EntityUpdate;

    /// <inheritdoc />
    protected override ServerUpdatePacketId ReliableEntityUpdateId => ServerUpdatePacketId.ReliableEntityUpdate;

    /// <inheritdoc />
    protected override ServerUpdatePacketId SaveUpdateId => ServerUpdatePacketId.SaveUpdate;

    /// <summary>
    /// Find an existing or create a new PlayerUpdate instance in the current update packet.
    /// </summary>
    /// <returns>The existing or new PlayerUpdate instance.</returns>
    private PlayerUpdate FindOrCreatePlayerUpdate() {
        return FindOrCreateSendingData<PlayerUpdate>(ServerUpdatePacketId.PlayerUpdate);
    }

    /// <summary>
    /// Update the player position in the current packet.
    /// </summary>
    /// <param name="position">Vector2 representing the new position.</param>
    public void UpdatePlayerPosition(Vector2 position) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Position);
            playerUpdate.Position = position;
        }
    }

    /// <summary>
    /// Update the player scale in the current packet.
    /// </summary>
    /// <param name="scale">The boolean scale.</param>
    public void UpdatePlayerScale(bool scale) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Scale);
            playerUpdate.Scale = scale;
        }
    }

    /// <summary>
    /// Update the player map position in the current packet.
    /// </summary>
    /// <param name="mapPosition">Vector2 representing the new map position.</param>
    public void UpdatePlayerMapPosition(Vector2 mapPosition) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.MapPosition);
            playerUpdate.MapPosition = mapPosition;
        }
    }

    /// <summary>
    /// Update whether the player has a map icon.
    /// </summary>
    /// <param name="hasIcon">Whether the player has a map icon.</param>
    public void UpdatePlayerMapIcon(bool hasIcon) {
        lock (Lock) {
            FindOrCreateSendingData<PlayerMapUpdate>(ServerUpdatePacketId.PlayerMapUpdate).HasIcon = hasIcon;
        }
    }

    /// <summary>
    /// Update the player animation in the current packet.
    /// </summary>
    /// <param name="clip">The animation clip.</param>
    /// <param name="frame">The frame of the animation.</param>
    /// <param name="effectInfo">Byte array of effect info.</param>
    public void UpdatePlayerAnimation(AnimationClip clip, int frame = 0, byte[]? effectInfo = null) {
        lock (Lock) {
            var playerUpdate = FindOrCreatePlayerUpdate();
            playerUpdate.UpdateTypes.Add(PlayerUpdateType.Animation);
            playerUpdate.AnimationInfos.Add(
                new AnimationInfo {
                    ClipId = (ushort) clip,
                    Frame = (byte) frame,
                    EffectInfo = effectInfo
                }
            );
        }
    }

    /// <summary>
    /// Add data to an entity's update in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="data">The entity network data to add.</param>
    public void AddEntityData(ushort entityId, EntityNetworkData data) {
        lock (Lock) {
            var entityUpdate =
                FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId, ReliableEntityUpdateId);
            entityUpdate.UpdateTypes.Add(EntityUpdateType.Data);
            entityUpdate.GenericData.Add(data);
        }
    }

    /// <summary>
    /// Set that the player has disconnected in the current packet.
    /// </summary>
    public void SetPlayerDisconnect() {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerDisconnect, new EmptyData());
        }
    }

    /// <summary>
    /// Set enter scene data in the current packet.
    /// </summary>
    /// <param name="sceneName">The name of the entered scene.</param>
    /// <param name="position">The position of the player.</param>
    /// <param name="scale">The scale of the player.</param>
    /// <param name="animationClipId">The animation clip ID of the player.</param>
    public void SetEnterSceneData(
        string sceneName,
        Vector2 position,
        bool scale,
        ushort animationClipId
    ) {
        var enterSceneData = new ServerPlayerEnterScene {
            NewSceneName = sceneName,
            Position = position,
            Scale = scale,
            AnimationClipId = animationClipId
        };

        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerEnterScene, enterSceneData);
        }
    }

    /// <summary>
    /// Set that the player has left the given scene in the current packet.
    /// </summary>
    /// <param name="sceneName">The name of the scene that the player left.</param>
    public void SetLeftScene(string sceneName) {
        var leaveSceneData = new ServerPlayerLeaveScene { SceneName = sceneName };

        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerLeaveScene, leaveSceneData);
        }
    }

    /// <summary>
    /// Set that the player has died in the current packet.
    /// </summary>
    public void SetDeath() {
        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(ServerUpdatePacketId.PlayerDeath, new ReliableEmptyData());
        }
    }

    /// <summary>
    /// Queue a chat message to be sent. At most one queued message is put in each outgoing packet.
    /// </summary>
    /// <param name="message">The string message.</param>
    public void SetChatMessage(string message) {
        lock (Lock) {
            _pendingChatMessages.Enqueue(message);
        }
    }

    /// <inheritdoc />
    protected override void PrepareCurrentPacket() {
        // Don't overwrite a chat message that is already in the packet
        if (_pendingChatMessages.Count == 0
            || CurrentUpdatePacket.TryGetSendingPacketData(ServerUpdatePacketId.ChatMessage, out _)) {
            return;
        }

        CurrentUpdatePacket.SetSendingPacketData(
            ServerUpdatePacketId.ChatMessage,
            new ChatMessage { Message = _pendingChatMessages.Dequeue() }
        );
    }

    /// <inheritdoc />
    protected override void ClearPendingData() {
        _pendingChatMessages.Clear();
    }

    /// <summary>
    /// Set server settings update.
    /// </summary>
    /// <param name="serverSettings">The server settings instance that contains the updated values.</param>
    public void SetServerSettingsUpdate(ServerSettings serverSettings) {
        SetServerSettingsData(ServerUpdatePacketId.ServerSettings, serverSettings);
    }

    /// <summary>
    /// Add a player setting update to the current packet.
    /// </summary>
    /// <param name="team">The team that the player would like to switch to, or null, if the team does not need to be
    /// updated.</param>
    /// <param name="skinId">The ID of the skin that the player would like to switch to, or null, if the skin does not
    /// need to be updated.</param>
    /// <param name="crestType">The type of crest that the player has switched to.</param>
    public void AddPlayerSettingUpdate(Team? team = null, byte? skinId = null, CrestType? crestType = null) {
        if (!team.HasValue && !skinId.HasValue && !crestType.HasValue) {
            return;
        }

        lock (Lock) {
            var playerSettingUpdate =
                FindOrCreateSendingData<ServerPlayerSettingUpdate>(ServerUpdatePacketId.PlayerSetting);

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
}
