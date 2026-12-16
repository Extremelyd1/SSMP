using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Org.BouncyCastle.Tls;
using SSMP.Api.Client;
using SSMP.Api.Client.Networking;
using SSMP.Logging;
using SSMP.Networking.Chunk;
using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Data;
using SSMP.Networking.Packet.Update;
using SSMP.Networking.Transport.Common;
using SSMP.Util;

namespace SSMP.Networking.Client;

/// <summary>
/// The networking client that manages the UDP client for sending and receiving data. This only
/// manages client side networking, e.g. sending to and receiving from the server.
/// </summary>
internal class NetClient : INetClient {
    /// <summary>
    /// The packet manager instance.
    /// </summary>
    private readonly PacketManager _packetManager;

    /// <summary>
    /// The client update manager for this net client.
    /// </summary>
    public ClientUpdateManager UpdateManager { get; }

    /// <summary>
    /// Event that is called when the client connects to a server.
    /// </summary>
    public event Action<ServerInfo>? ConnectEvent;

    /// <summary>
    /// Event that is called when the client fails to connect to a server.
    /// </summary>
    public event Action<ConnectionFailedResult>? ConnectFailedEvent;

    /// <summary>
    /// Event that is called when the client disconnects from a server.
    /// </summary>
    public event Action? DisconnectEvent;

    /// <summary>
    /// Event that is called when the client times out from a connection.
    /// </summary>
    public event Action? TimeoutEvent;

    /// <summary>
    /// The connection status of the client.
    /// </summary>
    public ClientConnectionStatus ConnectionStatus { get; private set; } = ClientConnectionStatus.NotConnected;

    /// <inheritdoc />
    public bool IsConnected => ConnectionStatus == ClientConnectionStatus.Connected;

    /// <summary>
    /// The encrypted transport instance for handling encrypted connections.
    /// </summary>
    private IEncryptedTransport? _transport;

    /// <summary>
    /// Chunk sender instance for sending large amounts of data.
    /// </summary>
    private readonly ChunkSender _chunkSender;

    /// <summary>
    /// Chunk receiver instance for receiving large amounts of data.
    /// </summary>
    private readonly ChunkReceiver _chunkReceiver;

    /// <summary>
    /// The client connection manager responsible for handling sending and receiving connection data.
    /// </summary>
    private readonly ClientConnectionManager _connectionManager;

    /// <summary>
    /// Lock object for synchronizing connection state changes. Never held while waiting on another thread.
    /// </summary>
    private readonly object _connectionLock = new();

    /// <summary>
    /// Lock that is held while the shared networking resources (update manager, chunk sender and receiver) are set up
    /// for a connection or torn down after it. A new connection therefore only reuses them once the teardown of the
    /// previous one has finished. Taken before <see cref="_connectionLock"/> when both are needed.
    /// </summary>
    private readonly object _resourceLock = new();

    /// <summary>
    /// The ID of the current connection attempt. It changes whenever an attempt begins or a connection ends, so work
    /// that belongs to an earlier attempt can tell it no longer owns the connection. Guarded by
    /// <see cref="_connectionLock"/>.
    /// </summary>
    private long _attemptId;

    /// <summary>
    /// The receive callback subscribed to <see cref="_transport"/>, which knows the attempt it belongs to. Guarded by
    /// <see cref="_connectionLock"/>.
    /// </summary>
    private Action<byte[], int>? _receiveHandler;

    /// <summary>
    /// Whether this client has been disposed, after which it cannot connect again. Guarded by
    /// <see cref="_connectionLock"/>.
    /// </summary>
    private bool _isDisposed;

    /// <summary>
    /// The number of ended connections whose teardown has not finished yet. A teardown can run on another thread, such
    /// as the update thread after a timeout, so a new connection waits for these before it reuses the shared
    /// resources. Guarded by <see cref="_connectionLock"/>.
    /// </summary>
    private int _pendingTeardowns;

    /// <summary>
    /// Lock that is held while received data is processed. The teardown takes it once before resetting the shared
    /// resources, so data that is still being processed for an ended connection finishes first.
    /// </summary>
    private readonly object _receiveLock = new();

    /// <summary>
    /// The ID of the attempt whose received data is being processed. Guarded by <see cref="_receiveLock"/>.
    /// </summary>
    private long _receivingAttemptId;

    /// <summary>
    /// The ID of the attempt whose shared resources are set up, so its received data can be processed. Data that the
    /// transport delivers before that would reach the update manager and chunk state of the previous connection.
    /// Guarded by <see cref="_receiveLock"/>.
    /// </summary>
    private long _readyAttemptId;

    /// <summary>
    /// The timeout callback subscribed to the update manager, which knows the attempt it belongs to. Guarded by
    /// <see cref="_resourceLock"/>.
    /// </summary>
    private Action? _timeoutHandler;

    /// <summary>
    /// Construct the net client with the given packet manager.
    /// </summary>
    /// <param name="packetManager">The packet manager instance.</param>
    public NetClient(PacketManager packetManager) {
        _packetManager = packetManager;

        // Create the update manager, which is reset in Connect for each new connection
        UpdateManager = new ClientUpdateManager();

        // Create chunk sender/receiver with delegates to the update manager
        _chunkSender = new ChunkSender(UpdateManager.SetSliceData);
        _chunkReceiver = new ChunkReceiver(UpdateManager.SetSliceAckData);
        UpdateManager.EnqueueChunkPacketAction = _chunkSender.EnqueuePacket;
        _connectionManager = new ClientConnectionManager(_packetManager, _chunkSender, _chunkReceiver);
        EnterPreAuthChunkMode();

        _connectionManager.ServerInfoReceivedEvent += OnServerInfoReceived;
    }

    /// <summary>
    /// Starts establishing a connection with the given host on the given port.
    /// </summary>
    /// <param name="address">The address to connect to.</param>
    /// <param name="port">The port to connect to.</param>
    /// <param name="username">The username to connect with.</param>
    /// <param name="authKey">The authentication key to use.</param>
    /// <param name="addonData">A list of addon data that the client has.</param>
    /// <param name="transport">The transport to use.</param>
    public void Connect(
        string address,
        int port,
        string username,
        string authKey,
        List<AddonData> addonData,
        IEncryptedTransport transport
    ) {
        if (!TryBeginConnecting(out var attemptId)) return;

        // Start a new thread for establishing the connection, otherwise Unity will hang
        new Thread(() => ConnectInBackground(attemptId, address, port, username, authKey, addonData, transport)) {
            IsBackground = true
        }.Start();
    }

    /// <summary>
    /// Move to the connecting state as a new attempt, disconnecting an existing connection first. Fails if another
    /// connection attempt is already in progress or the client was disposed.
    /// </summary>
    /// <param name="attemptId">The ID of the new attempt.</param>
    /// <returns>True if this call may start connecting; false otherwise.</returns>
    private bool TryBeginConnecting(out long attemptId) {
        lock (_connectionLock) {
            if (ConnectionStatus != ClientConnectionStatus.Connected) return TrySetConnecting(out attemptId);
        }

        Logger.Warn("Already connected, disconnecting first");
        InternalDisconnect(shouldFireEvent: false);

        lock (_connectionLock) {
            return TrySetConnecting(out attemptId);
        }
    }

    /// <summary>
    /// Move to the connecting state as a new attempt, unless a connection attempt is already in progress or the
    /// client was disposed. Must be called while holding <see cref="_connectionLock"/>.
    /// </summary>
    /// <param name="attemptId">The ID of the new attempt.</param>
    /// <returns>True if the state moved to connecting; false otherwise.</returns>
    private bool TrySetConnecting(out long attemptId) {
        attemptId = 0;

        if (_isDisposed) {
            Logger.Warn("Cannot connect with a disposed client");
            return false;
        }

        // Prevent multiple simultaneous connection attempts
        if (ConnectionStatus == ClientConnectionStatus.Connecting) {
            Logger.Warn("Connection attempt already in progress, ignoring duplicate request");
            return false;
        }

        ConnectionStatus = ClientConnectionStatus.Connecting;
        attemptId = ++_attemptId;
        return true;
    }

    /// <summary>
    /// Connect the transport and start the connection to the server. Runs on its own thread, so failures are reported
    /// through <see cref="HandleConnectFailed"/> instead of thrown.
    /// </summary>
    /// <param name="attemptId">The ID of this connection attempt.</param>
    /// <param name="address">The address to connect to.</param>
    /// <param name="port">The port to connect to.</param>
    /// <param name="username">The username to connect with.</param>
    /// <param name="authKey">The authentication key to use.</param>
    /// <param name="addonData">A list of addon data that the client has.</param>
    /// <param name="transport">The transport to use.</param>
    private void ConnectInBackground(
        long attemptId,
        string address,
        int port,
        string username,
        string authKey,
        List<AddonData> addonData,
        IEncryptedTransport transport
    ) {
        // The callback carries the attempt and its own leftover data, so data that an old transport delivers late
        // is dropped and cannot mix with the data of a new connection
        byte[]? leftoverData = null;
        Action<byte[], int> receiveHandler = (buffer, length) =>
            OnReceiveData(attemptId, buffer, length, ref leftoverData);

        try {
            if (!TryClaimTransport(attemptId, transport, receiveHandler)) return;

            // Use the parameter from here on, since _transport is cleared by a concurrent disconnect
            transport.DataReceivedEvent += receiveHandler;
            transport.Connect(address, port);

            StartConnection(attemptId, transport, receiveHandler, username, authKey, addonData);
        } catch (Exception e) {
            // An attempt that was already ended or replaced has no teardown left that closes this transport
            if (!HandleConnectFailed(attemptId, CreateFailedResult(e))) {
                CloseTransport(transport, receiveHandler);
            }
        }
    }

    /// <summary>
    /// Create the failed result for an exception thrown while connecting, and log it.
    /// </summary>
    /// <param name="exception">The exception that was thrown.</param>
    /// <returns>The result describing why the connection failed.</returns>
    private static ConnectionFailedResult CreateFailedResult(Exception exception) {
        switch (exception) {
            case TlsTimeoutException:
                Logger.Info("DTLS connection timed out");
                return new ConnectionFailedResult { Reason = ConnectionFailedReason.TimedOut };
            case SocketException:
                Logger.Error($"Failed to connect due to SocketException:\n{exception}");
                return new ConnectionFailedResult { Reason = ConnectionFailedReason.SocketException };
            case IOException:
                Logger.Error($"Failed to connect due to IOException:\n{exception}");
                return new ConnectionFailedResult { Reason = ConnectionFailedReason.IOException };
            default:
                Logger.Error($"Unexpected error during connection:\n{exception}");
                return new ConnectionFailedResult { Reason = ConnectionFailedReason.IOException };
        }
    }

    /// <summary>
    /// Make the given transport and receive callback the current ones, if the given attempt still owns the
    /// connection.
    /// </summary>
    /// <param name="attemptId">The ID of this connection attempt.</param>
    /// <param name="transport">The transport of this connection attempt.</param>
    /// <param name="receiveHandler">The receive callback of this connection attempt.</param>
    /// <returns>True if the attempt is still going; false if it was aborted or replaced.</returns>
    private bool TryClaimTransport(long attemptId, IEncryptedTransport transport, Action<byte[], int> receiveHandler) {
        lock (_connectionLock) {
            if (!IsCurrentAttempt(attemptId, ClientConnectionStatus.Connecting)) return false;

            _transport = transport;
            _receiveHandler = receiveHandler;
            return true;
        }
    }

    /// <summary>
    /// Start the update manager, chunk sender and connection handshake over the connected transport, once the
    /// teardown of a previous connection has finished. If the attempt was aborted or replaced while the transport
    /// connected, the transport is closed instead.
    /// </summary>
    /// <param name="attemptId">The ID of this connection attempt.</param>
    /// <param name="transport">The connected transport.</param>
    /// <param name="receiveHandler">The receive callback subscribed to the transport.</param>
    /// <param name="username">The username to connect with.</param>
    /// <param name="authKey">The authentication key to use.</param>
    /// <param name="addonData">A list of addon data that the client has.</param>
    private void StartConnection(
        long attemptId,
        IEncryptedTransport transport,
        Action<byte[], int> receiveHandler,
        string username,
        string authKey,
        List<AddonData> addonData
    ) {
        // Waited for before taking the resource lock, because the teardowns need it
        WaitForPendingTeardowns();

        lock (_resourceLock) {
            bool ownsConnection;
            lock (_connectionLock) {
                ownsConnection = IsCurrentAttempt(attemptId, ClientConnectionStatus.Connecting);
            }

            // A disconnect from here on only ends the attempt, its teardown waits for this setup to finish
            if (ownsConnection) {
                UpdateManager.Transport = transport;
                UpdateManager.Reset();
                UpdateManager.StartUpdates();
                _chunkSender.Start();
                EnterPreAuthChunkMode();

                _timeoutHandler = () => OnTimedOut(attemptId);
                UpdateManager.TimeoutEvent += _timeoutHandler;

                lock (_receiveLock) {
                    _readyAttemptId = attemptId;
                }

                _connectionManager.StartConnection(username, authKey, addonData);
                return;
            }
        }

        // Aborted while the transport connected, closed outside the locks because closing can block
        CloseTransport(transport, receiveHandler);
    }

    /// <summary>
    /// Wait until the teardown of every ended connection has finished.
    /// </summary>
    private void WaitForPendingTeardowns() {
        lock (_connectionLock) {
            while (_pendingTeardowns > 0) {
                Monitor.Wait(_connectionLock);
            }
        }
    }

    /// <summary>
    /// Whether the given attempt still owns the connection in the given state. Must be called while holding
    /// <see cref="_connectionLock"/>.
    /// </summary>
    /// <param name="attemptId">The ID of the connection attempt.</param>
    /// <param name="status">The state the connection must be in.</param>
    private bool IsCurrentAttempt(long attemptId, ClientConnectionStatus status) {
        return _attemptId == attemptId && ConnectionStatus == status;
    }

    /// <summary>
    /// Disconnect from the current server.
    /// </summary>
    public void Disconnect() => InternalDisconnect();

    /// <summary>
    /// Dispose of the network client and its owned disposable resources.
    /// </summary>
    public void Dispose() {
        lock (_connectionLock) {
            _isDisposed = true;
        }

        InternalDisconnect(shouldFireEvent: false);

        // A teardown that another thread may still be running uses the chunk sender
        WaitForPendingTeardowns();
        lock (_resourceLock) {
            _chunkSender.Dispose();
        }
    }

    /// <summary>
    /// Disconnect whatever connection or connection attempt there is.
    /// </summary>
    /// <param name="shouldFireEvent">Whether to fire DisconnectEvent. Set to false when cleaning up an old connection
    /// before immediately starting a new one.</param>
    private void InternalDisconnect(bool shouldFireEvent = true) {
        if (!TryEndConnection(null, false, out var transport, out var receiveHandler)) return;

        FinishDisconnect(transport, receiveHandler, shouldFireEvent);
    }

    /// <summary>
    /// End the connection if it matches, by moving to the not connected state and taking the transport. The check and
    /// the change happen together under the lock, so exactly one caller ends a connection. That caller must finish
    /// with <see cref="FinishDisconnect"/>, which runs the teardown that a new connection waits for.
    /// </summary>
    /// <param name="attemptId">The attempt that must own the connection, or null for any.</param>
    /// <param name="onlyIfConnecting">Whether the connection must still be connecting, i.e. not yet accepted.</param>
    /// <param name="transport">The transport of the connection, if one was claimed.</param>
    /// <param name="receiveHandler">The receive callback subscribed to the transport, if any.</param>
    /// <returns>True if this call ended the connection; false if it did not match.</returns>
    private bool TryEndConnection(
        long? attemptId,
        bool onlyIfConnecting,
        out IEncryptedTransport? transport,
        out Action<byte[], int>? receiveHandler
    ) {
        lock (_connectionLock) {
            transport = null;
            receiveHandler = null;

            if (ConnectionStatus == ClientConnectionStatus.NotConnected ||
                (attemptId.HasValue && _attemptId != attemptId.Value) ||
                (onlyIfConnecting && ConnectionStatus != ClientConnectionStatus.Connecting)) {
                return false;
            }

            ConnectionStatus = ClientConnectionStatus.NotConnected;
            _pendingTeardowns++;

            // A new ID, so work of the attempt that just ended can no longer act on the connection
            _attemptId++;

            transport = _transport;
            receiveHandler = _receiveHandler;
            _transport = null;
            _receiveHandler = null;
            return true;
        }
    }

    /// <summary>
    /// Tear down an ended connection and optionally notify listeners.
    /// </summary>
    /// <param name="transport">The transport of the connection, if any.</param>
    /// <param name="receiveHandler">The receive callback subscribed to the transport, if any.</param>
    /// <param name="shouldFireEvent">Whether to fire DisconnectEvent.</param>
    private void FinishDisconnect(
        IEncryptedTransport? transport,
        Action<byte[], int>? receiveHandler,
        bool shouldFireEvent
    ) {
        try {
            lock (_resourceLock) {
                TearDownConnection(transport, receiveHandler);
            }
        } finally {
            EndPendingTeardown();
        }

        // Fire DisconnectEvent on main thread for all disconnects (internal or explicit)
        // This provides a consistent notification for observers to clean up resources
        if (shouldFireEvent) {
            RaiseOnMainThread(() => DisconnectEvent?.Invoke(), nameof(DisconnectEvent));
        }
    }

    /// <summary>
    /// Mark the teardown of an ended connection as finished and wake a connection that waits for it.
    /// </summary>
    private void EndPendingTeardown() {
        lock (_connectionLock) {
            _pendingTeardowns--;
            Monitor.PulseAll(_connectionLock);
        }
    }

    /// <summary>
    /// Stop the update manager and chunk transfer, clear the addon packet handlers and close the given transport.
    /// Each step is tried on its own, so one failing step does not skip the others. Must be called while holding
    /// <see cref="_resourceLock"/>.
    /// </summary>
    /// <param name="transport">The transport to close, if any.</param>
    /// <param name="receiveHandler">The receive callback subscribed to the transport, if any.</param>
    private void TearDownConnection(IEncryptedTransport? transport, Action<byte[], int>? receiveHandler) {
        // Data that was still being processed for the ended connection finishes first, later data is dropped
        lock (_receiveLock) {
        }

        TryCleanup(UpdateManager.StopUpdates, "stopping updates");
        UpdateManager.TimeoutEvent -= _timeoutHandler;
        _timeoutHandler = null;
        TryCleanup(_chunkSender.Stop, "stopping the chunk sender");
        TryCleanup(_chunkReceiver.Reset, "resetting the chunk receiver");
        EnterPreAuthChunkMode();

        // Their IDs become invalid with the connection
        TryCleanup(_packetManager.ClearClientAddonUpdatePacketHandlers, "clearing the addon packet handlers");

        if (transport != null) {
            CloseTransport(transport, receiveHandler);
        }
    }

    /// <summary>
    /// Unsubscribe the receive callback from the given transport and disconnect it.
    /// </summary>
    /// <param name="transport">The transport to close.</param>
    /// <param name="receiveHandler">The receive callback subscribed to the transport, if any.</param>
    private static void CloseTransport(IEncryptedTransport transport, Action<byte[], int>? receiveHandler) {
        if (receiveHandler != null) {
            transport.DataReceivedEvent -= receiveHandler;
        }

        TryCleanup(transport.Disconnect, "disconnecting the transport");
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
            Logger.Error($"Error in NetClient while {description}: {e}");
        }
    }

    /// <summary>
    /// Callback method for when the transport of the given attempt receives data. Data for an attempt that no longer
    /// owns the connection is dropped. This will update the update manager that we have received data, handle packet
    /// creation from raw data, handle login responses, and forward received packets to the packet manager.
    /// </summary>
    /// <param name="attemptId">The ID of the attempt whose transport received the data.</param>
    /// <param name="buffer">Byte array containing the received bytes.</param>
    /// <param name="length">The number of bytes in the <paramref name="buffer"/>.</param>
    /// <param name="leftoverData">Received data of this attempt that was not included in a packet yet.</param>
    private void OnReceiveData(long attemptId, byte[] buffer, int length, ref byte[]? leftoverData) {
        lock (_receiveLock) {
            if (Interlocked.Read(ref _attemptId) != attemptId ||
                ConnectionStatus == ClientConnectionStatus.NotConnected) {
                Logger.Debug("Received data for a connection that already ended, ignoring");
                return;
            }

            if (_readyAttemptId != attemptId) {
                Logger.Debug("Received data before the connection was set up, ignoring");
                return;
            }

            _receivingAttemptId = attemptId;
            var packets = PacketManager.HandleReceivedData(buffer, length, ref leftoverData);

            foreach (var packet in packets) {
                try {
                    HandleReceivedPacket(packet);
                } catch (Exception e) {
                    Logger.Error($"Error processing incoming packet: {e}");
                }
            }
        }
    }

    /// <summary>
    /// Read a single received packet, track its sequence and acknowledgements, hand its chunk data to the chunk
    /// sender and receiver, and hand the rest to the packet manager once connected.
    /// </summary>
    /// <param name="packet">The raw received packet.</param>
    private void HandleReceivedPacket(Packet.Packet packet) {
        var clientUpdatePacket = new ClientUpdatePacket();
        if (!clientUpdatePacket.ReadPacket(packet)) {
            // If ReadPacket returns false, we received a malformed packet, which we simply ignore for now
            return;
        }

        // Route all transports through UpdateManager for sequence/ACK tracking
        // UpdateManager will skip UDP-specific logic for Steam transports
        UpdateManager.OnReceivePacket<ClientUpdatePacket, ClientUpdatePacketId>(clientUpdatePacket);

        HandleChunkData(clientUpdatePacket.GetPacketData());

        // Then, if we are already connected to a server,
        // we let the packet manager handle the rest of the packet data
        if (ConnectionStatus == ClientConnectionStatus.Connected) {
            _packetManager.HandleClientUpdatePacket(clientUpdatePacket);
        }
    }

    /// <summary>
    /// Take the slice and slice ack data out of the given packet data and hand them to the chunk receiver and sender,
    /// so the packet manager only sees the rest.
    /// </summary>
    /// <param name="packetData">The packet data of a received packet.</param>
    private void HandleChunkData(Dictionary<ClientUpdatePacketId, IPacketData> packetData) {
        if (packetData.Remove(ClientUpdatePacketId.Slice, out var sliceData)) {
            _chunkReceiver.ProcessReceivedData((SliceData) sliceData);
        }

        if (packetData.Remove(ClientUpdatePacketId.SliceAck, out var sliceAckData)) {
            _chunkSender.ProcessReceivedData((SliceAckData) sliceAckData);
        }
    }

    /// <summary>
    /// Callback method for when the server answered the connection request. Runs on the receive thread inside
    /// <see cref="OnReceiveData"/>, so the answer is tied to the attempt whose transport delivered it before it is
    /// handled on the main thread.
    /// </summary>
    /// <param name="serverInfo">The server info with the connection result.</param>
    private void OnServerInfoReceived(ServerInfo serverInfo) {
        var attemptId = _receivingAttemptId;
        RaiseOnMainThread(() => HandleServerInfo(attemptId, serverInfo), nameof(HandleServerInfo));
    }

    /// <summary>
    /// Accept or fail the given connection attempt with the answer of the server.
    /// </summary>
    /// <param name="attemptId">The ID of the connection attempt that the server answered.</param>
    /// <param name="serverInfo">The server info with the connection result.</param>
    private void HandleServerInfo(long attemptId, ServerInfo serverInfo) {
        if (serverInfo.ConnectionResult == ServerConnectionResult.Accepted) {
            OnConnectionAccepted(attemptId, serverInfo);
        } else {
            HandleConnectFailed(attemptId, CreateRejectedResult(serverInfo));
        }
    }

    /// <summary>
    /// Move to the connected state after the server accepted the connection, and notify listeners. Does nothing if
    /// the attempt is no longer connecting, e.g. because it was disconnected or timed out in the meantime.
    /// </summary>
    /// <param name="attemptId">The ID of the connection attempt that was accepted.</param>
    /// <param name="serverInfo">The server info of the accepted connection.</param>
    private void OnConnectionAccepted(long attemptId, ServerInfo serverInfo) {
        lock (_connectionLock) {
            // The check and the change happen together, so a disconnect or failure cannot be undone by the acceptance
            if (!IsCurrentAttempt(attemptId, ClientConnectionStatus.Connecting)) return;

            Logger.Debug("Connection to server accepted");
            ConnectionStatus = ClientConnectionStatus.Connected;
            EnterPostAuthChunkMode();
        }

        RaiseOnMainThreadIfCurrent(
            attemptId, ClientConnectionStatus.Connected, () => ConnectEvent?.Invoke(serverInfo), nameof(ConnectEvent)
        );
    }

    /// <summary>
    /// Create the failed result for a connection that the server rejected.
    /// </summary>
    /// <param name="serverInfo">The server info with the rejection.</param>
    /// <returns>The result describing why the connection was rejected.</returns>
    private static ConnectionFailedResult CreateRejectedResult(ServerInfo serverInfo) {
        if (serverInfo.ConnectionResult == ServerConnectionResult.InvalidAddons) {
            return new ConnectionInvalidAddonsResult {
                Reason = ConnectionFailedReason.InvalidAddons,
                AddonData = serverInfo.AddonData
            };
        }

        return new ConnectionFailedMessageResult {
            Reason = ConnectionFailedReason.Other,
            Message = serverInfo.ConnectionRejectedMessage
        };
    }

    /// <summary>
    /// Callback method for when the update manager of the given attempt times out. Fails the attempt while it is
    /// connecting, or notifies listeners when it is connected.
    /// </summary>
    /// <param name="attemptId">The ID of the connection attempt that timed out.</param>
    private void OnTimedOut(long attemptId) {
        // Failing checks the state atomically, so an acceptance that wins the race still gets the connected timeout
        var result = new ConnectionFailedResult { Reason = ConnectionFailedReason.TimedOut };
        if (HandleConnectFailed(attemptId, result)) return;

        RaiseOnMainThreadIfCurrent(
            attemptId, ClientConnectionStatus.Connected, () => TimeoutEvent?.Invoke(), nameof(TimeoutEvent)
        );
    }

    /// <summary>
    /// Handles a failed connection attempt with the given result. Only the attempt that is still connecting can fail,
    /// so a late failure of an earlier attempt, a disconnect or an acceptance in the meantime all win over it.
    /// </summary>
    /// <param name="attemptId">The ID of the connection attempt that failed.</param>
    /// <param name="result">The connection failed result containing failure details.</param>
    /// <returns>True if this call ended the attempt; false if it no longer owned the connection.</returns>
    private bool HandleConnectFailed(long attemptId, ConnectionFailedResult result) {
        if (!TryEndConnection(attemptId, true, out var transport, out var receiveHandler)) return false;

        FinishDisconnect(transport, receiveHandler, shouldFireEvent: true);

        // Ending the attempt moved the ID one up, so the event is skipped once a newer attempt has begun
        RaiseOnMainThreadIfCurrent(
            attemptId + 1,
            ClientConnectionStatus.NotConnected,
            () => ConnectFailedEvent?.Invoke(result),
            nameof(ConnectFailedEvent)
        );
        return true;
    }

    /// <summary>
    /// Raise an event on the main thread, if the given attempt still owns the connection in the given state by the
    /// time the main thread runs it. A queued event of an earlier connection therefore cannot act on a later one.
    /// </summary>
    /// <param name="attemptId">The ID of the connection attempt that the event belongs to.</param>
    /// <param name="status">The state the connection must still be in.</param>
    /// <param name="raise">The action that raises the event.</param>
    /// <param name="eventName">The name of the event, for logging.</param>
    private void RaiseOnMainThreadIfCurrent(
        long attemptId,
        ClientConnectionStatus status,
        Action raise,
        string eventName
    ) {
        RaiseOnMainThread(() => {
                lock (_connectionLock) {
                    if (!IsCurrentAttempt(attemptId, status)) return;
                }

                raise();
            }, eventName
        );
    }

    /// <summary>
    /// Raise an event on the main thread. A throwing handler is logged, so it cannot break the other actions that the
    /// main thread runs.
    /// </summary>
    /// <param name="raise">The action that raises the event.</param>
    /// <param name="eventName">The name of the event, for logging.</param>
    private static void RaiseOnMainThread(Action raise, string eventName) {
        ThreadUtil.RunActionOnMainThread(() => {
                try {
                    raise();
                } catch (Exception e) {
                    Logger.Error($"Error in {eventName}: {e}");
                }
            }
        );
    }

    /// <summary>
    /// Configures chunk handling for the pre-authentication phase.
    /// </summary>
    /// <remarks>
    /// Before the server accepts the connection, the client only allows small chunks
    /// required for the connection handshake. Addon chunk traffic is disabled because
    /// addon packet IDs are not valid until authentication succeeds.
    /// </remarks>
    private void EnterPreAuthChunkMode() {
        _chunkReceiver.MaxAllowedChunkSize = ConnectionManager.MaxPreAuthChunkSize;
        _connectionManager.AllowAddonChunks = false;
    }

    /// <summary>
    /// Configures chunk handling for the post-authentication phase.
    /// </summary>
    /// <remarks>
    /// After the server accepts the connection, normal chunk limits are restored and
    /// addon chunk traffic is enabled because addon packet IDs have been assigned.
    /// </remarks>
    private void EnterPostAuthChunkMode() {
        _chunkReceiver.MaxAllowedChunkSize = ConnectionManager.MaxChunkSize;
        _connectionManager.AllowAddonChunks = true;
    }

    /// <inheritdoc />
    public IClientAddonNetworkSender<TPacketId> GetNetworkSender<TPacketId>(
        ClientAddon addon
    ) where TPacketId : Enum {
        ValidateAddon(addon);

        // Check whether there already is a network sender for the given addon
        if (addon.NetworkSender != null) {
            if (addon.NetworkSender is not IClientAddonNetworkSender<TPacketId> addonNetworkSender) {
                throw new InvalidOperationException(
                    "Cannot request network senders with differing generic parameters"
                );
            }

            return addonNetworkSender;
        }

        // Otherwise create one, store it and return it
        var newAddonNetworkSender = new ClientAddonNetworkSender<TPacketId>(this, addon);
        addon.NetworkSender = newAddonNetworkSender;

        return newAddonNetworkSender;
    }

    /// <summary>
    /// Validates that an addon is non-null and has requested network access.
    /// </summary>
    private static void ValidateAddon(ClientAddon addon) {
        if (addon == null) {
            throw new ArgumentNullException(nameof(addon));
        }

        if (!addon.NeedsNetwork) {
            throw new InvalidOperationException("Addon has not requested network access through property");
        }
    }

    /// <inheritdoc />
    public IClientAddonNetworkReceiver<TPacketId> GetNetworkReceiver<TPacketId>(
        ClientAddon addon,
        Func<TPacketId, IPacketData> packetInstantiator
    ) where TPacketId : Enum {
        ValidateAddon(addon);

        if (packetInstantiator == null) {
            throw new ArgumentNullException(nameof(packetInstantiator));
        }

        // Check whether an existing network receiver exists
        if (addon.NetworkReceiver != null) {
            if (addon.NetworkReceiver is not IClientAddonNetworkReceiver<TPacketId> existingReceiver) {
                throw new InvalidOperationException(
                    "Cannot request network receivers with differing generic parameters"
                );
            }

            return existingReceiver;
        }

        // Otherwise create one, store it and return it
        var networkReceiver = new ClientAddonNetworkReceiver<TPacketId>(addon, _packetManager);
        networkReceiver.AssignAddonPacketInfo(packetInstantiator);
        addon.NetworkReceiver = networkReceiver;

        return networkReceiver;
    }
}
