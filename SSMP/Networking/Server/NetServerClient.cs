using System;
using System.Collections.Concurrent;
using SSMP.Networking.Chunk;
using SSMP.Networking.Packet;
using SSMP.Networking.Transport.Common;

namespace SSMP.Networking.Server;

/// <summary>
/// A client managed by the server. This is only used for communication from server to client.
/// </summary>
internal class NetServerClient : IDisposable {
    /// <summary>
    /// Lock object for atomic static ID generation.
    /// </summary>
    private static readonly object IdLock = new();

    /// <summary>
    /// Lock object for thread-safe disposal.
    /// </summary>
    private readonly object _disposeLock = new();

    /// <summary>
    /// Flag indicating whether this client has been disposed.
    /// </summary>
    private bool _isDisposed;

    /// <summary>
    /// Concurrent dictionary for the set of IDs that are used. We use a dictionary because there is no
    /// standard implementation for a concurrent set.
    /// </summary>
    private static readonly ConcurrentDictionary<ushort, byte> UsedIds = new();

    /// <summary>
    /// The last ID that was assigned.
    /// </summary>
    private static ushort _lastId;

    /// <summary>
    /// The ID of this client.
    /// </summary>
    public ushort Id { get; }

    /// <summary>
    /// Whether the client is registered.
    /// </summary>
    public bool IsRegistered { get; set; }

    /// <summary>
    /// The update manager for the client.
    /// </summary>
    public ServerUpdateManager UpdateManager { get; }

    /// <summary>
    /// The chunk sender instance for sending large amounts of data.
    /// </summary>
    public ChunkSender ChunkSender { get; }

    /// <summary>
    /// The chunk receiver instance for receiving large amounts of data.
    /// </summary>
    public ChunkReceiver ChunkReceiver { get; }

    /// <summary>
    /// The connection manager for the client.
    /// </summary>
    public ServerConnectionManager ConnectionManager { get; }

    /// <summary>
    /// The transport client for this server client.
    /// </summary>
    public IEncryptedTransportClient TransportClient { get; }

    /// <summary>
    /// Received data of this client that was not included in a packet object yet. Only used by the server processing
    /// thread. Kept per client, because the start of a packet from one client must never be joined with data from
    /// another.
    /// </summary>
    public byte[]? LeftoverData;

    /// <summary>
    /// Construct the client with the given transport client.
    /// </summary>
    /// <param name="transportClient">The encrypted transport client.</param>
    /// <param name="packetManager">The packet manager used on the server.</param>
    public NetServerClient(IEncryptedTransportClient transportClient, PacketManager packetManager) {
        TransportClient = transportClient;

        Id = GetId();

        UpdateManager = new ServerUpdateManager {
            TransportClient = transportClient
        };
        // Create chunk sender/receiver with delegates to the update manager
        ChunkSender = new ChunkSender(UpdateManager.SetSliceData);
        ChunkReceiver = new ChunkReceiver(UpdateManager.SetSliceAckData) {
            MaxAllowedChunkSize = Networking.ConnectionManager.MaxPreAuthChunkSize
        };
        UpdateManager.EnqueueChunkPacketAction = ChunkSender.EnqueuePacket;
        ConnectionManager = new ServerConnectionManager(packetManager, ChunkSender, ChunkReceiver, Id);
    }

    /// <summary>
    /// Run the given start of this client, unless it was already disposed. Start and dispose never overlap, so a client
    /// that is removed while it starts is disposed after the start and nothing it started keeps running.
    /// </summary>
    /// <param name="start">The action that starts the client.</param>
    /// <returns>True if the start ran; false if the client was already disposed.</returns>
    public bool TryStart(Action start) {
        lock (_disposeLock) {
            if (_isDisposed) {
                return false;
            }

            start();
            return true;
        }
    }

    /// <summary>
    /// Disconnect the client from the server.
    /// </summary>
    private void Disconnect() {
        UsedIds.TryRemove(Id, out _);

        UpdateManager.StopUpdates();
        ChunkSender.Stop();
        // Reset chunk receiver state to prevent stale _chunkId on reconnect
        ChunkReceiver.Reset();
        ConnectionManager.StopAcceptingConnection();
    }

    /// <summary>
    /// Dispose of the client and its owned disposable resources.
    /// </summary>
    public void Dispose() {
        lock (_disposeLock) {
            if (_isDisposed) {
                return;
            }

            _isDisposed = true;
        }

        Disconnect();
        ChunkSender.Dispose();
    }

    /// <summary>
    /// Resets the static ID counter and used IDs.
    /// Should be called when the server is stopped to ensure the next server session starts with ID 0.
    /// </summary>
    public static void ResetIds() {
        lock (IdLock) {
            UsedIds.Clear();
            _lastId = 0;
        }
    }

    /// <summary>
    /// Get a new ID that is not in use by another client.
    /// </summary>
    /// <returns>An unused ID.</returns>
    private static ushort GetId() {
        lock (IdLock) {
            ushort newId;
            do {
                newId = _lastId++;
            } while (UsedIds.ContainsKey(newId));

            UsedIds[newId] = 0;
            return newId;
        }
    }
}
