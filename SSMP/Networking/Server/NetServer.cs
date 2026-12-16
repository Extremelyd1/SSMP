using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using SSMP.Api.Server;
using SSMP.Api.Server.Networking;
using SSMP.Logging;
using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Connection;
using SSMP.Networking.Packet.Data;
using SSMP.Networking.Packet.Update;
using SSMP.Networking.Transport.Common;

namespace SSMP.Networking.Server;

/// <summary>
/// Server that manages connection with clients.
/// </summary>
internal class NetServer : INetServer {
    /// <summary>
    /// The time to throttle a client after they were rejected connection in milliseconds.
    /// </summary>
    private const int ThrottleTime = 2500;

    /// <summary>
    /// The packet manager instance.
    /// </summary>
    private readonly PacketManager _packetManager;

    /// <summary>
    /// Underlying encrypted transport server instance.
    /// </summary>
    private IEncryptedTransportServer? _transportServer;

    /// <summary>
    /// Dictionary mapping client IDs to net server clients.
    /// </summary>
    private readonly ConcurrentDictionary<ushort, NetServerClient> _clientsById;

    /// <summary>
    /// Reverse lookup from transport client to net server client, kept in sync with <see cref="_clientsById"/>.
    /// </summary>
    private readonly ConcurrentDictionary<IEncryptedTransportClient, NetServerClient> _clientsByTransport;

    /// <summary>
    /// Lock that is held while a client is added to or removed from <see cref="_clientsById"/> and
    /// <see cref="_clientsByTransport"/>, so the two always change together.
    /// </summary>
    private readonly object _clientsLock = new();

    /// <summary>
    /// Transport clients whose client was removed, so data they sent that is still queued cannot create a new
    /// client. Compared by object identity, which relies on the transports creating a new transport client for every
    /// new connection; a reused one would be ignored. Weak, so entries disappear together with their transport client.
    /// Written under <see cref="_clientsLock"/>.
    /// </summary>
    private readonly ConditionalWeakTable<IEncryptedTransportClient, object> _retiredTransportClients = new();

    /// <summary>
    /// The value stored for a retired transport client in <see cref="_retiredTransportClients"/>.
    /// </summary>
    private static readonly object RetiredMarker = new();

    /// <summary>
    /// Dictionary for throttling clients by their endpoint.
    /// Maps endpoint to a stopwatch tracking their last connection attempt.
    /// Steam clients (which return null ThrottleKey) are not throttled.
    /// </summary>
    private readonly ConcurrentDictionary<IPEndPoint, Stopwatch> _throttledClients;

    /// <summary>
    /// Concurrent queue that contains received data from a client ready for processing. Replaced on every start and
    /// captured by the receive callbacks and the processing thread of that start, so data that a stopping transport
    /// still delivers ends up in a queue that is no longer processed.
    /// </summary>
    private ConcurrentQueue<ReceivedData> _receivedQueue;

    /// <summary>
    /// Wait handle for inter-thread signaling when new data is ready to be processed.
    /// </summary>
    private readonly AutoResetEvent _processingWaitHandle;

    /// <summary>
    /// Cancellation token source for all threads of the server.
    /// </summary>
    private CancellationTokenSource? _taskTokenSource;

    /// <summary>
    /// Processing thread for handling received data.
    /// </summary>
    private Thread? _processingThread;

    /// <summary>
    /// Event that is called when a client times out.
    /// </summary>
    public event Action<ushort>? ClientTimeoutEvent;

    /// <summary>
    /// Event that is called when the server shuts down.
    /// </summary>
    public event Action? ShutdownEvent;

    /// <summary>
    /// Event that is called when a new client wants to connect.
    /// </summary>
    public event Action<NetServerClient, ClientInfo, ServerInfo>? ConnectionRequestEvent;

    /// <inheritdoc />
    public bool IsStarted { get; private set; }

    public NetServer(
        PacketManager packetManager
    ) {
        _packetManager = packetManager;

        _clientsById = new ConcurrentDictionary<ushort, NetServerClient>();
        _clientsByTransport = new ConcurrentDictionary<IEncryptedTransportClient, NetServerClient>();
        _throttledClients = new ConcurrentDictionary<IPEndPoint, Stopwatch>();

        _receivedQueue = new ConcurrentQueue<ReceivedData>();

        _processingWaitHandle = new AutoResetEvent(false);
    }

    /// <summary>
    /// Starts the server on the given port.
    /// </summary>
    /// <param name="port">The networking port.</param>
    /// <param name="transportServer">The transport server to use.</param>
    public void Start(int port, IEncryptedTransportServer transportServer) {
        if (transportServer == null) {
            throw new ArgumentNullException(nameof(transportServer));
        }

        if (IsStarted) {
            Stop();
        }

        Logger.Info($"Starting NetServer on port {port}");

        _packetManager.RegisterServerConnectionPacketHandler<ClientInfo>(
            ServerConnectionPacketId.ClientInfo,
            OnClientInfoReceived
        );

        IsStarted = true;

        StartProcessingThread();

        // Subscribe before starting, so a client that connects right away is not missed
        _transportServer = transportServer;
        _transportServer.ClientConnectedEvent += OnClientConnected;

        try {
            _transportServer.Start(port);
        } catch {
            // The transport server may have started part of itself and clients may already have connected
            TearDown();
            throw;
        }
    }

    /// <summary>
    /// Start the thread that processes received data, with a new cancellation token.
    /// </summary>
    private void StartProcessingThread() {
        _taskTokenSource = new CancellationTokenSource();

        _receivedQueue = new ConcurrentQueue<ReceivedData>();

        var queue = _receivedQueue;
        var token = _taskTokenSource.Token;
        _processingThread = new Thread(() => StartProcessing(queue, token)) { IsBackground = true };
        _processingThread.Start();
    }

    /// <summary>
    /// Callback when a new client connects via any transport.
    /// Subscribe to the client's data event and enqueue received data in the queue of the current start.
    /// </summary>
    private void OnClientConnected(IEncryptedTransportClient transportClient) {
        var queue = _receivedQueue;
        transportClient.DataReceivedEvent += (buffer, length) => {
            queue.Enqueue(
                new ReceivedData {
                    TransportClient = transportClient,
                    Buffer = buffer,
                    NumReceived = length
                }
            );
            _processingWaitHandle.Set();
        };
    }

    /// <summary>
    /// Starts processing queued network data.
    /// </summary>
    /// <param name="queue">The queue with the received data of this start.</param>
    /// <param name="token">The cancellation token for checking whether this task is requested to cancel.</param>
    private void StartProcessing(ConcurrentQueue<ReceivedData> queue, CancellationToken token) {
        WaitHandle[] waitHandles = [_processingWaitHandle, token.WaitHandle];

        while (!token.IsCancellationRequested) {
            WaitHandle.WaitAny(waitHandles);

            // Process all available items in one go
            while (queue.TryDequeue(out var receivedData)) {
                if (token.IsCancellationRequested) break;

                // One bad entry must not kill the thread that processes every client
                try {
                    ProcessReceivedData(receivedData);
                } catch (Exception e) {
                    Logger.Error($"Error processing received data on server processing thread: {e}");
                }
            }
        }
    }

    /// <summary>
    /// Processes a single received data entry, routing it to its client (creating one if needed).
    /// </summary>
    /// <param name="receivedData">The received data to process.</param>
    private void ProcessReceivedData(ReceivedData receivedData) {
        var client = GetOrCreateClient(receivedData.TransportClient);
        if (client == null) return;

        var packets = PacketManager.HandleReceivedData(
            receivedData.Buffer,
            receivedData.NumReceived,
            ref client.LeftoverData
        );

        HandleClientPackets(client, packets);
    }

    /// <summary>
    /// Find the client of the given transport client, or create one for a new client that wants to connect.
    /// </summary>
    /// <param name="transportClient">The transport client that sent data.</param>
    /// <returns>The client, or null if the transport client was removed or is still throttled.</returns>
    private NetServerClient? GetOrCreateClient(IEncryptedTransportClient transportClient) {
        if (_clientsByTransport.TryGetValue(transportClient, out var client)) {
            return client;
        }

        if (IsThrottled(transportClient)) {
            return null;
        }

        // We didn't find a client with the given identifier, so we assume it is a new client that wants to connect
        return CreateNewClient(transportClient);
    }

    /// <summary>
    /// Check whether the given transport client is throttled after a rejected connection. A throttled client that
    /// keeps sending is throttled longer, so it times out; a client whose throttle ran out is no longer tracked.
    /// Steam clients have no endpoint and are never throttled.
    /// </summary>
    /// <param name="transportClient">The transport client that sent data.</param>
    /// <returns>True if its data should be ignored.</returns>
    private bool IsThrottled(IEncryptedTransportClient transportClient) {
        var throttleKey = transportClient.EndPoint;
        if (throttleKey == null || !_throttledClients.TryGetValue(throttleKey, out var clientStopwatch)) {
            return false;
        }

        if (clientStopwatch.ElapsedMilliseconds < ThrottleTime) {
            // Reset stopwatch and ignore packets so the client times out
            clientStopwatch.Restart();
            return true;
        }

        // Stopwatch exceeds max throttle time so we remove the client from the dict
        _throttledClients.TryRemove(throttleKey, out _);
        return false;
    }

    /// <summary>
    /// Throttle the given transport client, so that the data it sends is ignored for a while.
    /// </summary>
    /// <param name="transportClient">The transport client to throttle.</param>
    private void Throttle(IEncryptedTransportClient transportClient) {
        var throttleKey = transportClient.EndPoint;
        if (throttleKey != null) {
            _throttledClients[throttleKey] = Stopwatch.StartNew();
        }
    }

    /// <summary>
    /// Create a new client and start sending UDP updates and registering the timeout event.
    /// </summary>
    /// <param name="transportClient">The transport client to create the client from.</param>
    /// <returns>A new net server client instance, or null if the transport client was removed before or the ID is
    /// still taken.</returns>
    private NetServerClient? CreateNewClient(IEncryptedTransportClient transportClient) {
        NetServerClient netServerClient;

        // Added before it starts, so its timeouts always find it to remove it
        lock (_clientsLock) {
            // Checked under the lock, because removing a client retires its transport client under the same lock
            if (_retiredTransportClients.TryGetValue(transportClient, out _)) {
                Logger.Debug($"Received data from removed client: {transportClient.ToDisplayString()}, ignoring");
                return null;
            }

            Logger.Info(
                $"Received packet from unknown client: {transportClient.ToDisplayString()}, creating new client"
            );

            netServerClient = new NetServerClient(transportClient, _packetManager);
            if (!_clientsById.TryAdd(netServerClient.Id, netServerClient)) {
                Logger.Error($"Client ID {netServerClient.Id} is still taken, ignoring new client");
                return null;
            }

            _clientsByTransport[transportClient] = netServerClient;
        }

        return TryStartClient(netServerClient) ? netServerClient : null;
    }

    /// <summary>
    /// Start the given client, unless it was removed in the meantime. A client that fails to start is removed.
    /// </summary>
    /// <param name="client">The client to start.</param>
    /// <returns>True if the client started; false if it was removed.</returns>
    private bool TryStartClient(NetServerClient client) {
        try {
            return client.TryStart(() => StartClient(client));
        } catch (Exception e) {
            Logger.Error($"Failed to start client {client.Id}: {e}");
            RemoveClient(client);
            return false;
        }
    }

    /// <summary>
    /// Start the chunk sender, connection handling and updates of the given client, with its timeouts handled.
    /// </summary>
    /// <param name="client">The client to start.</param>
    private void StartClient(NetServerClient client) {
        client.ChunkSender.Start();

        client.ConnectionManager.ConnectionRequestEvent += OnConnectionRequest;
        client.ConnectionManager.ConnectionTimeoutEvent += () => HandleClientTimeout(client);
        client.ConnectionManager.StartAcceptingConnection();

        client.UpdateManager.TimeoutEvent += () => HandleClientTimeout(client);
        client.UpdateManager.StartUpdates();
    }

    /// <summary>
    /// Handles the event when a client times out. Disconnects the UDP client and cleans up any references
    /// to the client.
    /// </summary>
    /// <param name="client">The client that timed out.</param>
    private void HandleClientTimeout(NetServerClient client) {
        // The connection timeout, the update timeout and a disconnect can race, only the first one handles it
        if (!RemoveClient(client)) return;

        // Only execute the client timeout callback if the client is registered and thus has an ID
        if (client.IsRegistered) {
            ClientTimeoutEvent?.Invoke(client.Id);
        }

        Logger.Info($"Client {client.Id} timed out");
    }

    /// <summary>
    /// Tears down the given client: removes all references to it, disposes it and disconnects its transport client.
    /// </summary>
    /// <param name="client">The client to remove.</param>
    /// <returns>True if this call removed the client; false if it was already removed.</returns>
    private bool RemoveClient(NetServerClient client) {
        lock (_clientsLock) {
            // The ID may already belong to a newer client, which is left alone
            if (!_clientsById.TryGetValue(client.Id, out var current) || current != client) {
                return false;
            }

            _clientsById.TryRemove(client.Id, out _);
            _clientsByTransport.TryRemove(client.TransportClient, out _);
            _retiredTransportClients.AddOrUpdate(client.TransportClient, RetiredMarker);
        }

        // Each step on its own, so a failing dispose does not leave the transport client connected
        TryCleanup(client.Dispose, $"disposing client {client.Id}");
        TryCleanup(
            () => _transportServer?.DisconnectClient(client.TransportClient), $"disconnecting client {client.Id}"
        );
        return true;
    }

    /// <summary>
    /// Run a cleanup step, logging instead of throwing if it fails so the remaining steps still run.
    /// </summary>
    /// <param name="step">The cleanup step.</param>
    /// <param name="description">What the step does, for logging.</param>
    private static void TryCleanup(Action step, string description) {
        try {
            step();
        } catch (Exception e) {
            Logger.Error($"Error in NetServer while {description}: {e}");
        }
    }

    /// <summary>
    /// Handle a list of packets from a registered client.
    /// </summary>
    /// <param name="client">The registered client.</param>
    /// <param name="packets">The list of packets to handle.</param>
    private void HandleClientPackets(NetServerClient client, List<Packet.Packet> packets) {
        foreach (var packet in packets) {
            HandleClientPacket(client, packet);
        }
    }

    /// <summary>
    /// Read a single packet from the given client, track its sequence and acknowledgements, hand its chunk data to the
    /// client's chunk sender and receiver, and hand the rest to the packet manager once the client is registered.
    /// </summary>
    /// <param name="client">The client that sent the packet.</param>
    /// <param name="packet">The raw packet.</param>
    private void HandleClientPacket(NetServerClient client, Packet.Packet packet) {
        // Connection-phase packets are handled via ChunkReceiver, not here.
        // That includes both ClientInfo and the deliberate reuse of connection packets for chunked addon payloads.
        // All packets here should therefore be ServerUpdatePackets.
        var serverUpdatePacket = new ServerUpdatePacket();
        if (!serverUpdatePacket.ReadPacket(packet)) {
            // A client that is still connecting and sends garbage is throttled
            if (!client.IsRegistered) {
                Logger.Debug($"Received malformed packet from client: {client.TransportClient.ToDisplayString()}");
                Throttle(client.TransportClient);
            }

            return;
        }

        // Route all transports through UpdateManager for sequence/ACK tracking
        // UpdateManager will skip UDP-specific logic for Steam transports
        client.UpdateManager.OnReceivePacket<ServerUpdatePacket, ServerUpdatePacketId>(serverUpdatePacket);

        HandleChunkData(client, serverUpdatePacket.GetPacketData());

        if (client.IsRegistered) {
            _packetManager.HandleServerUpdatePacket(client.Id, serverUpdatePacket);
        }
    }

    /// <summary>
    /// Take the slice and slice ack data out of the given packet data and hand them to the client's chunk receiver
    /// and sender, so the packet manager only sees the rest.
    /// </summary>
    /// <param name="client">The client that sent the packet.</param>
    /// <param name="packetData">The packet data of the received packet.</param>
    private static void HandleChunkData(
        NetServerClient client,
        Dictionary<ServerUpdatePacketId, IPacketData> packetData
    ) {
        if (packetData.Remove(ServerUpdatePacketId.Slice, out var sliceData)) {
            client.ChunkReceiver.ProcessReceivedData((SliceData) sliceData);
        }

        if (packetData.Remove(ServerUpdatePacketId.SliceAck, out var sliceAckData)) {
            client.ChunkSender.ProcessReceivedData((SliceAckData) sliceAckData);
        }
    }

    /// <summary>
    /// Callback method for when a connection request is received.
    /// </summary>
    /// <param name="clientId">The ID of the client.</param>
    /// <param name="clientInfo">The client info instance containing details about the client.</param>
    /// <param name="serverInfo">The server info instance that should be modified to reflect whether the client's
    /// connection is accepted or not.</param>
    private void OnConnectionRequest(ushort clientId, ClientInfo clientInfo, ServerInfo serverInfo) {
        if (!_clientsById.TryGetValue(clientId, out var client)) {
            Logger.Error($"Connection request for client without known ID: {clientId}");
            serverInfo.ConnectionResult = ServerConnectionResult.RejectedOther;
            serverInfo.ConnectionRejectedMessage = "Unknown client";

            return;
        }

        // Invoke the connection request event ourselves first, then check the result
        ConnectionRequestEvent?.Invoke(client, clientInfo, serverInfo);

        if (serverInfo.ConnectionResult == ServerConnectionResult.Accepted) {
            Logger.Debug(
                $"Connection request for client ID {clientId} was accepted, finishing connection sends, " +
                "then registering client"
            );

            client.ConnectionManager.FinishConnection(() => RegisterClient(client));
        } else {
            // Connection rejected - stop accepting new connection attempts immediately
            // FinishConnection and throttling will be handled in OnClientInfoReceived after
            // ServerInfo has been sent
            client.ConnectionManager.StopAcceptingConnection();
        }
    }

    /// <summary>
    /// Register a client whose connection was accepted, once the connection data finished sending: it may then send
    /// full size chunks and addon chunks, and its update packets are handled.
    /// </summary>
    /// <param name="client">The accepted client.</param>
    private static void RegisterClient(NetServerClient client) {
        Logger.Debug("Connection has finished sending data, registering client");

        client.IsRegistered = true;
        client.ChunkReceiver.MaxAllowedChunkSize = ConnectionManager.MaxChunkSize;
        client.ConnectionManager.AllowAddonChunks = true;
        client.ConnectionManager.StopAcceptingConnection();
    }

    /// <summary>
    /// Callback method for when client info is received in a connection packet.
    /// </summary>
    /// <param name="clientId">The ID of the client that sent the client info.</param>
    /// <param name="clientInfo">The client info instance.</param>
    private void OnClientInfoReceived(ushort clientId, ClientInfo clientInfo) {
        if (!_clientsById.TryGetValue(clientId, out var client)) {
            Logger.Error($"ClientInfo received from client without known ID: {clientId}");
            return;
        }

        // ProcessClientInfo will invoke OnConnectionRequest which populates the serverInfo,
        // and then send the ServerInfo packet to the client
        var serverInfo = client.ConnectionManager.ProcessClientInfo(clientInfo);

        // If connection was rejected, we need to finish sending the rejection message
        // and then disconnect + throttle the client
        if (serverInfo.ConnectionResult != ServerConnectionResult.Accepted) {
            // The rejection message has now been enqueued (by ProcessClientInfo -> SendServerInfo)
            // Wait for it to finish sending, then disconnect and throttle
            client.ConnectionManager.FinishConnection(() => {
                    // By the client itself, so a newer client that reused the ID is left alone
                    if (!RemoveClient(client)) return;

                    Logger.Info($"Client {client.Id} disconnected");
                    Throttle(client.TransportClient);
                }
            );
        }
    }

    /// <summary>
    /// Stops the server and cleans up everything.
    /// </summary>
    public void Stop() {
        if (!IsStarted) {
            return;
        }

        Logger.Info("Stopping NetServer");

        TearDown();

        // Invoke the shutdown event to notify all registered parties of the shutdown
        ShutdownEvent?.Invoke();
    }

    /// <summary>
    /// Stop the processing thread, the clients and the transport server, and clear all state, so the server can be
    /// started again.
    /// </summary>
    private void TearDown() {
        IsStarted = false;

        StopProcessingThread();

        // Deregister the client info handler to prevent leaks when restarting the server
        _packetManager.DeregisterServerConnectionPacketHandler(ServerConnectionPacketId.ClientInfo);

        DisposeAllClients();

        // Stop transport AFTER disconnecting clients to ensure we can send disconnect packets
        if (_transportServer != null) {
            _transportServer.ClientConnectedEvent -= OnClientConnected;
            TryCleanup(_transportServer.Stop, "stopping the transport server");
        }

        // Reset client IDs so the next session starts from 0
        NetServerClient.ResetIds();

        // Clean up throttled clients
        _throttledClients.Clear();
    }

    /// <summary>
    /// Cancel the processing thread and wait for it to exit, for at most a second.
    /// </summary>
    private void StopProcessingThread() {
        _taskTokenSource?.Cancel();

        if (_processingThread is { IsAlive: true } && !_processingThread.Join(1000)) {
            // TODO: Stop currently falls back to best-effort teardown after the join timeout.
            // TODO: Revisit shutdown sequencing so processing cannot observe partially torn-down state.
            Logger.Warn("Processing thread did not exit within timeout");
        }

        _processingThread = null;
        _taskTokenSource?.Dispose();
        _taskTokenSource = null;
    }

    /// <summary>
    /// Dispose every client and forget them.
    /// </summary>
    private void DisposeAllClients() {
        List<NetServerClient> clients;

        lock (_clientsLock) {
            clients = [.._clientsById.Values];

            // Retired like a single removal, so a processing thread that missed the join cannot recreate them
            foreach (var client in clients) {
                _retiredTransportClients.AddOrUpdate(client.TransportClient, RetiredMarker);
            }

            _clientsById.Clear();
            _clientsByTransport.Clear();
        }

        foreach (var client in clients) {
            TryCleanup(client.Dispose, $"disposing client {client.Id}");
        }
    }

    /// <summary>
    /// Callback method for when a client disconnects from the server.
    /// </summary>
    /// <param name="id">The ID of the client.</param>
    public void OnClientDisconnect(ushort id) {
        if (!_clientsById.TryGetValue(id, out var client)) {
            Logger.Warn($"Handling disconnect from ID {id}, but there's no matching client");
            return;
        }

        if (RemoveClient(client)) {
            Logger.Info($"Client {id} disconnected");
        }
    }

    /// <summary>
    /// Get the update manager for the client with the given ID.
    /// </summary>
    /// <param name="id">The ID of the client.</param>
    /// <returns>The update manager for the client, or null if there does not exist a client with the
    /// given ID.</returns>
    public ServerUpdateManager? GetUpdateManagerForClient(ushort id) {
        if (!_clientsById.TryGetValue(id, out var netServerClient)) {
            return null;
        }

        return netServerClient.UpdateManager;
    }

    /// <summary>
    /// Execute a given action for the update manager of all connected clients.
    /// </summary>
    /// <param name="dataAction">The action to execute with each update manager.</param>
    public void SetDataForAllClients(Action<ServerUpdateManager> dataAction) {
        foreach (var netServerClient in _clientsById.Values) {
            dataAction(netServerClient.UpdateManager);
        }
    }

    /// <inheritdoc />
    public IServerAddonNetworkSender<TPacketId> GetNetworkSender<TPacketId>(
        ServerAddon addon
    ) where TPacketId : Enum {
        ValidateAddon(addon);

        // Check whether there already is a network sender for the given addon
        if (addon.NetworkSender != null) {
            if (addon.NetworkSender is not IServerAddonNetworkSender<TPacketId> addonNetworkSender) {
                throw new InvalidOperationException(
                    "Cannot request network senders with differing generic parameters"
                );
            }

            return addonNetworkSender;
        }

        // Otherwise create one, store it and return it
        var newAddonNetworkSender = new ServerAddonNetworkSender<TPacketId>(this, addon);
        addon.NetworkSender = newAddonNetworkSender;

        return newAddonNetworkSender;
    }

    /// <inheritdoc />
    public IServerAddonNetworkReceiver<TPacketId> GetNetworkReceiver<TPacketId>(
        ServerAddon addon,
        Func<TPacketId, IPacketData> packetInstantiator
    ) where TPacketId : Enum {
        ValidateAddon(addon);

        if (packetInstantiator == null) {
            throw new ArgumentNullException(nameof(packetInstantiator));
        }

        if (!addon.Id.HasValue) {
            throw new InvalidOperationException("Addon has no ID assigned");
        }

        var networkReceiver = GetOrCreateNetworkReceiver<TPacketId>(addon);

        // After we know that this call did not use a different generic, we can update packet info
        var addonPacketInfo = new AddonPacketInfo(
            // Transform the packet instantiator function from a TPacketId as parameter to byte
            networkReceiver.TransformPacketInstantiator(packetInstantiator),
            (byte) Enum.GetValues(typeof(TPacketId)).Length
        );
        ServerUpdatePacket.AddonPacketInfoDict[addon.Id.Value] = addonPacketInfo;
        ServerConnectionPacket.AddonPacketInfoDict[addon.Id.Value] = addonPacketInfo;

        return networkReceiver;
    }

    /// <summary>
    /// Get the network receiver of the given addon, creating one if it has none yet.
    /// </summary>
    /// <param name="addon">The addon to get the network receiver for.</param>
    /// <typeparam name="TPacketId">The packet ID type of the network receiver.</typeparam>
    /// <returns>The network receiver of the addon.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the addon already has a network receiver with a
    /// different packet ID type.</exception>
    private ServerAddonNetworkReceiver<TPacketId> GetOrCreateNetworkReceiver<TPacketId>(ServerAddon addon)
        where TPacketId : Enum {
        if (addon.NetworkReceiver == null) {
            var networkReceiver = new ServerAddonNetworkReceiver<TPacketId>(addon, _packetManager);
            addon.NetworkReceiver = networkReceiver;
            return networkReceiver;
        }

        if (addon.NetworkReceiver is not ServerAddonNetworkReceiver<TPacketId> existingReceiver) {
            throw new InvalidOperationException("Cannot request network receivers with differing generic parameters");
        }

        return existingReceiver;
    }

    /// <summary>
    /// Validates that an addon is non-null and has requested network access. Without network access the addon has
    /// no ID, so it cannot send or receive network data.
    /// </summary>
    /// <param name="addon">The addon to validate.</param>
    /// <exception cref="ArgumentNullException">Thrown if the addon is null.</exception>
    /// <exception cref="InvalidOperationException">Thrown if the addon has not requested network access.</exception>
    private static void ValidateAddon(ServerAddon addon) {
        if (addon == null) {
            throw new ArgumentNullException(nameof(addon));
        }

        if (!addon.NeedsNetwork) {
            throw new InvalidOperationException("Addon has not requested network access through property");
        }
    }
}

/// <summary>
/// Data class for storing received data from a given IP end-point.
/// </summary>
internal class ReceivedData {
    /// <summary>
    /// The transport client that sent this data.
    /// </summary>
    public required IEncryptedTransportClient TransportClient { get; init; }

    /// <summary>
    /// Byte array of the buffer containing received data.
    /// </summary>
    public required byte[] Buffer { get; init; }

    /// <summary>
    /// The number of bytes in the buffer that were received. The rest of the buffer is empty.
    /// </summary>
    public int NumReceived { get; init; }
}
