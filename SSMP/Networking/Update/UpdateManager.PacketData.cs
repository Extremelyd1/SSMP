using System;
using System.Collections.Generic;
using SSMP.Game.Client.Entity;
using SSMP.Game.Settings;
using SSMP.Math;
using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Data;
using SSMP.Networking.Packet.Update;

namespace SSMP.Networking.Update;

// Packet data setters of the update manager: everything that fills the outgoing update packet.
internal abstract partial class UpdateManager<TOutgoing, TPacketId>
    where TOutgoing : UpdatePacket<TPacketId>, new()
    where TPacketId : Enum {
    #region Packet IDs

    /// <summary>
    /// The packet ID of slice data.
    /// </summary>
    protected abstract TPacketId SliceId { get; }

    /// <summary>
    /// The packet ID of slice acknowledgement data.
    /// </summary>
    protected abstract TPacketId SliceAckId { get; }

    /// <summary>
    /// The packet ID of entity spawn data.
    /// </summary>
    protected abstract TPacketId EntitySpawnId { get; }

    /// <summary>
    /// The packet ID of (unreliable) entity updates.
    /// </summary>
    protected abstract TPacketId EntityUpdateId { get; }

    /// <summary>
    /// The packet ID of reliable entity updates.
    /// </summary>
    protected abstract TPacketId ReliableEntityUpdateId { get; }

    /// <summary>
    /// The packet ID of save updates.
    /// </summary>
    protected abstract TPacketId SaveUpdateId { get; }

    #endregion

    #region Chunk slices

    /// <summary>
    /// Send a slice packet immediately, bypassing the gameplay tick loop.
    /// </summary>
    /// <param name="chunkId">The ID of the chunk the slice belongs to.</param>
    /// <param name="sliceId">The ID of the slice within the chunk.</param>
    /// <param name="numSlices">The number of slices in the chunk.</param>
    /// <param name="data">The raw data in the slice as a byte array.</param>
    public void SetSliceData(byte chunkId, ushort sliceId, ushort numSlices, byte[] data) {
        var slicePacket = new TOutgoing();
        slicePacket.SetSendingPacketData(SliceId, new SliceData {
            ChunkId = chunkId,
            SliceId = sliceId,
            NumSlices = numSlices,
            Data = data
        });
        SendSlicePacket(slicePacket);
    }

    /// <summary>
    /// Set slice acknowledgement data in the current packet.
    /// </summary>
    /// <param name="chunkId">The ID of the chunk the slice belongs to.</param>
    /// <param name="numSlices">The number of slices in the chunk.</param>
    /// <param name="acked">A boolean array containing whether a certain slice in the chunk was acknowledged.</param>
    public void SetSliceAckData(byte chunkId, ushort numSlices, bool[] acked) {
        var sliceAckData = new SliceAckData {
            ChunkId = chunkId,
            NumSlices = numSlices,
            Acked = acked
        };

        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(SliceAckId, sliceAckData);
        }
    }

    #endregion

    #region Entities

    /// <summary>
    /// Set entity spawn data for an entity that spawned later in the scene.
    /// </summary>
    /// <param name="id">The ID of the entity.</param>
    /// <param name="spawningType">The type of the entity that spawned the new entity.</param>
    /// <param name="spawnedType">The type of the entity that was spawned.</param>
    public void SetEntitySpawn(ushort id, EntityType spawningType, EntityType spawnedType) {
        lock (Lock) {
            var entitySpawnCollection = GetOrCreateCollection<EntitySpawn>(EntitySpawnId);
            entitySpawnCollection.DataInstances.Add(
                new EntitySpawn {
                    Id = id,
                    SpawningType = spawningType,
                    SpawnedType = spawnedType
                }
            );
        }
    }

    /// <summary>
    /// Update an entity's position in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="position">The new position of the entity.</param>
    public void UpdateEntityPosition(ushort entityId, Vector2 position) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId, EntityUpdateId);
            entityUpdate.UpdateTypes.Add(EntityUpdateType.Position);
            entityUpdate.Position = position;
        }
    }

    /// <summary>
    /// Update an entity's scale in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="scale">The scale data of the entity.</param>
    public void UpdateEntityScale(ushort entityId, EntityUpdate.ScaleData scale) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId, EntityUpdateId);
            entityUpdate.UpdateTypes.Add(EntityUpdateType.Scale);
            entityUpdate.Scale = scale;
        }
    }

    /// <summary>
    /// Update an entity's animation ID in the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="animationId">The new animation ID of the entity.</param>
    /// <param name="animationWrapMode">The wrap mode of the animation of the entity.</param>
    public void UpdateEntityAnimation(ushort entityId, byte animationId, byte animationWrapMode) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<EntityUpdate>(entityId, EntityUpdateId);
            entityUpdate.UpdateTypes.Add(EntityUpdateType.Animation);
            entityUpdate.AnimationId = animationId;
            entityUpdate.AnimationWrapMode = animationWrapMode;
        }
    }

    /// <summary>
    /// Update whether an entity is active or not.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="isActive">Whether the entity is active or not.</param>
    public void UpdateEntityIsActive(ushort entityId, bool isActive) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId, ReliableEntityUpdateId);
            entityUpdate.UpdateTypes.Add(EntityUpdateType.Active);
            entityUpdate.IsActive = isActive;
        }
    }

    /// <summary>
    /// Add host entity FSM data to the current packet.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="fsmIndex">The index of the FSM of the entity.</param>
    /// <param name="data">The host FSM data to add.</param>
    public void AddEntityHostFsmData(ushort entityId, byte fsmIndex, EntityHostFsmData data) {
        lock (Lock) {
            var entityUpdate = FindOrCreateEntityUpdate<ReliableEntityUpdate>(entityId, ReliableEntityUpdateId);
            entityUpdate.UpdateTypes.Add(EntityUpdateType.HostFsm);

            if (entityUpdate.HostFsmData.TryGetValue(fsmIndex, out var existingData)) {
                existingData.MergeData(data);
            } else {
                var pooledData = ObjectPool<EntityHostFsmData>.Get();
                pooledData.MergeData(data);
                entityUpdate.HostFsmData.Add(fsmIndex, pooledData);
            }
        }
    }

    #endregion

    #region Save data and settings

    /// <summary>
    /// Set save update data.
    /// </summary>
    /// <param name="index">The index of the save data entry.</param>
    /// <param name="value">The array of bytes that represents the changed value.</param>
    public void SetSaveUpdate(ushort index, byte[] value) {
        lock (Lock) {
            var saveUpdateCollection = GetOrCreateCollection<SaveUpdate>(SaveUpdateId);
            saveUpdateCollection.DataInstances.Add(
                new SaveUpdate {
                    SaveDataIndex = index,
                    Value = value
                }
            );
        }
    }

    /// <summary>
    /// Set a server settings update in the current packet.
    /// </summary>
    /// <param name="packetId">The ID of the server settings packet data.</param>
    /// <param name="serverSettings">The server settings instance that contains the updated values.</param>
    protected void SetServerSettingsData(TPacketId packetId, ServerSettings serverSettings) {
        var settingsUpdate = new ServerSettingsUpdate { ServerSettings = serverSettings };

        lock (Lock) {
            CurrentUpdatePacket.SetSendingPacketData(packetId, settingsUpdate);
        }
    }

    #endregion

    #region Addon data

    /// <summary>
    /// Set (non-collection) addon data to be networked for the addon with the given ID.
    /// </summary>
    /// <param name="addonId">The ID of the addon.</param>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <param name="packetIdSize">The size of the packet ID space.</param>
    /// <param name="packetData">The packet data to send.</param>
    public void SetAddonData(
        byte addonId,
        byte packetId,
        byte packetIdSize,
        IPacketData packetData
    ) {
        lock (Lock) {
            Packet.Packet.ValidateSize(packetData);
            var addonPacketData = GetOrCreateAddonPacketData(addonId, packetIdSize);
            addonPacketData.PacketData[packetId] = packetData;
        }
    }

    /// <summary>
    /// Set addon data as a collection to be networked for the addon with the given ID.
    /// </summary>
    /// <param name="addonId">The ID of the addon.</param>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <param name="packetIdSize">The size of the packet ID space.</param>
    /// <param name="packetData">The packet data to send.</param>
    /// <typeparam name="TPacketData">The type of the packet data in the collection.</typeparam>
    /// <exception cref="InvalidOperationException">Thrown if the packet data could not be added.</exception>
    public void SetAddonDataAsCollection<TPacketData>(
        byte addonId,
        byte packetId,
        byte packetIdSize,
        TPacketData packetData
    ) where TPacketData : IPacketData, new() {
        lock (Lock) {
            var addonPacketData = GetOrCreateAddonPacketData(addonId, packetIdSize);
            var collection = GetOrCreateAddonCollection<TPacketData>(addonPacketData, packetId, out var isNew);

            var previousCount = collection.DataInstances.Count;
            if (packetData is RawPacketDataCollection packetDataAsCollection) {
                collection.DataInstances.AddRange(packetDataAsCollection.DataInstances);
            } else {
                collection.DataInstances.Add(packetData);
            }

            try {
                Packet.Packet.ValidateSize(addonPacketData.PacketData[packetId]);
            } catch {
                // Undo the add, so the data that does not fit leaves the packet as it was
                collection.DataInstances.RemoveRange(previousCount, collection.DataInstances.Count - previousCount);
                if (isNew) {
                    addonPacketData.PacketData.Remove(packetId);
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Get the collection of the given addon packet ID, creating an empty one if there is none. Must be called while
    /// holding <see cref="Lock"/>.
    /// </summary>
    /// <param name="addonPacketData">The packet data of the addon.</param>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <param name="isNew">Whether the collection was created by this call.</param>
    /// <typeparam name="TPacketData">The type of the packet data in the collection.</typeparam>
    /// <returns>The collection for the packet ID.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the packet ID already holds non-collection data.
    /// </exception>
    private static RawPacketDataCollection GetOrCreateAddonCollection<TPacketData>(
        AddonPacketData addonPacketData,
        byte packetId,
        out bool isNew
    ) where TPacketData : IPacketData, new() {
        isNew = !addonPacketData.PacketData.TryGetValue(packetId, out var existingPacketData);
        if (isNew) {
            existingPacketData = new PacketDataCollection<TPacketData>();
            addonPacketData.PacketData[packetId] = existingPacketData;
        }

        if (existingPacketData is not RawPacketDataCollection collection) {
            throw new InvalidOperationException("Could not add addon data with existing non-collection data");
        }

        return collection;
    }

    /// <summary>
    /// Either get or create an AddonPacketData instance for the given addon.
    /// </summary>
    /// <param name="addonId">The ID of the addon.</param>
    /// <param name="packetIdSize">The size of the packet ID space.</param>
    /// <returns>The addon packet data instance.</returns>
    private AddonPacketData GetOrCreateAddonPacketData(byte addonId, byte packetIdSize) {
        if (CurrentUpdatePacket.TryGetSendingAddonPacketData(addonId, out var addonPacketData)) {
            return addonPacketData;
        }

        addonPacketData = new AddonPacketData(packetIdSize);
        CurrentUpdatePacket.SetSendingAddonPacketData(addonId, addonPacketData);
        return addonPacketData;
    }

    #endregion

    #region Packet data helpers

    /// <summary>
    /// The outgoing packet currently indexed by <see cref="_entityUpdatesById"/>.
    /// </summary>
    private TOutgoing? _entityUpdateIndexPacket;

    /// <summary>
    /// Entity updates in the indexed packet, keyed by packet and entity identifiers.
    /// </summary>
    private readonly Dictionary<(TPacketId PacketId, ushort EntityId), BaseEntityUpdate> _entityUpdatesById = new();

    /// <summary>
    /// Find an existing or create a new single packet data instance of the given type in the current packet.
    /// Must be called while holding <see cref="Lock"/>.
    /// </summary>
    /// <param name="packetId">The ID of the packet data.</param>
    /// <typeparam name="T">The type of the packet data.</typeparam>
    /// <returns>The existing or new packet data instance.</returns>
    protected T FindOrCreateSendingData<T>(TPacketId packetId) where T : class, IPacketData, new() {
        if (!CurrentUpdatePacket.TryGetSendingPacketData(packetId, out var packetData)) {
            packetData = new T();
            CurrentUpdatePacket.SetSendingPacketData(packetId, packetData);
        }

        return (T) packetData;
    }

    /// <summary>
    /// Get or create a packet data collection for the specified packet ID.
    /// Must be called while holding <see cref="Lock"/>.
    /// </summary>
    protected PacketDataCollection<T> GetOrCreateCollection<T>(TPacketId packetId)
        where T : IPacketData, new() {
        if (CurrentUpdatePacket.TryGetSendingPacketData(packetId, out var packetData)) {
            return (PacketDataCollection<T>) packetData;
        }

        var collection = new PacketDataCollection<T>();
        CurrentUpdatePacket.SetSendingPacketData(packetId, collection);
        return collection;
    }

    /// <summary>
    /// Find an existing or create a new entity update instance in the current update packet.
    /// Must be called while holding <see cref="Lock"/>.
    /// </summary>
    /// <param name="entityId">The ID of the entity.</param>
    /// <param name="packetId">The packet ID for the entity update type.</param>
    /// <typeparam name="T">The type of the entity update. Either <see cref="EntityUpdate"/> or
    /// <see cref="ReliableEntityUpdate"/>.</typeparam>
    /// <returns>The existing or new entity update instance.</returns>
    protected T FindOrCreateEntityUpdate<T>(ushort entityId, TPacketId packetId)
        where T : BaseEntityUpdate, new() {
        // Start a fresh index per packet.
        if (!ReferenceEquals(_entityUpdateIndexPacket, CurrentUpdatePacket)) {
            _entityUpdateIndexPacket = CurrentUpdatePacket;
            _entityUpdatesById.Clear();
        }

        var key = (packetId, entityId);
        // Reuse the update already queued.
        if (_entityUpdatesById.TryGetValue(key, out var existingUpdate)) {
            return (T) existingUpdate;
        }

        var entityUpdateCollection = GetOrCreateCollection<T>(packetId);

        // Create new entity update
        var entityUpdate = new T { Id = entityId };
        entityUpdateCollection.DataInstances.Add(entityUpdate);
        // Index the newly queued update.
        _entityUpdatesById.Add(key, entityUpdate);
        return entityUpdate;
    }

    #endregion
}
