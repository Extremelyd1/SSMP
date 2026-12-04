using System;
using System.Diagnostics;
using System.Threading;
using SSMP.Logging;
using SSMP.Networking.Packet.Update;

namespace SSMP.Networking.Update;

/// <summary>
/// Class that manages sending the update packet. Has a simple congestion avoidance system to
/// avoid flooding the channel.
/// </summary>
/// <remarks>
/// This file holds the lifecycle, the send loop and receiving. The transport and writing to it are in
/// UpdateManager.Transport.cs, the methods that fill the outgoing update packet are in UpdateManager.PacketData.cs,
/// and acknowledging received packets is done by <see cref="SequenceTracker"/>.
/// </remarks>
internal abstract partial class UpdateManager<TOutgoing, TPacketId>
    where TOutgoing : UpdatePacket<TPacketId>, new()
    where TPacketId : Enum {
    #region Constants

    /// <summary>
    /// The time in milliseconds to disconnect after not receiving any updates.
    /// </summary>
    private const int ConnectionTimeout = 5000;

    #endregion

    #region Fields

    /// <summary>
    /// The RTT tracker for measuring round-trip times.
    /// Lazily initialized only when transport requires sequencing.
    /// </summary>
    private RttTracker? _rttTracker;

    /// <summary>
    /// The reliability manager for packet loss detection and resending.
    /// Lazily initialized only when transport requires reliability.
    /// </summary>
    private ReliabilityManager<TOutgoing, TPacketId>? _reliabilityManager;

    /// <summary>
    /// The UDP congestion manager instance. Null if congestion management is disabled.
    /// Lazily initialized only when transport requires sequencing.
    /// </summary>
    private CongestionManager<TOutgoing, TPacketId>? _congestionManager;

    /// <summary>
    /// Thread for running the precise send loop.
    /// Replaces System.Timers.Timer for better consistency and reduced jitter.
    /// </summary>
    private Thread? _sendThread;

    /// <summary>
    /// Cancellation token source to stop the send loop safely.
    /// </summary>
    private CancellationTokenSource? _cancellationTokenSource;

    /// <summary>
    /// The timestamp of the last received packet.
    /// Used to check for connection timeouts.
    /// </summary>
    private DateTime _lastReceiveTime;

    /// <summary>
    /// The last sent sequence number.
    /// </summary>
    private ushort _localSequence;

    /// <summary>
    /// Tracks the received sequence numbers for acknowledging them. Only used when the transport requires sequencing,
    /// and only accessed while holding <see cref="Lock"/>.
    /// </summary>
    private readonly SequenceTracker _sequenceTracker = new();

    /// <summary>
    /// Whether this update manager is actually updating and sending packets (1) or not (0).
    /// </summary>
    private int _isUpdating;

    #endregion

    #region Properties and events

    /// <summary>
    /// The current update packet being assembled. Protected for subclass access.
    /// </summary>
    protected TOutgoing CurrentUpdatePacket { get; private set; }

    /// <summary>
    /// Lock object for synchronizing packet assembly. Protected for subclass access.
    /// </summary>
    protected object Lock { get; } = new();

    /// <summary>
    /// The current send rate in milliseconds between sending packets.
    /// </summary>
    public int CurrentSendRate { get; set; } = CongestionManager<TOutgoing, TPacketId>.HighSendRate;

    /// <summary>
    /// Moving average of round trip time (RTT) between sending and receiving a packet.
    /// Works for all transports including Steam.
    /// </summary>
    public int AverageRtt => _rttTracker != null ? (int) System.Math.Round(_rttTracker.AverageRtt) : 0;

    /// <summary>
    /// Event that is called when the client times out.
    /// </summary>
    public event Action? TimeoutEvent;

    /// <summary>
    /// Action to enqueue a packet for chunked sending.
    /// </summary>
    public Action<Packet.Packet>? EnqueueChunkPacketAction { get; set; }

    #endregion

    #region Lifecycle

    /// <summary>
    /// Construct the update manager with a UDP socket.
    /// </summary>
    protected UpdateManager() {
        CurrentUpdatePacket = new TOutgoing();
    }

    /// <summary>
    /// Lazily initializes managers only when the transport requires them.
    /// RttTracker is always initialized for ping display, even for Steam.
    /// </summary>
    private void InitializeManagersIfNeeded() {
        // Always initialize RTT tracker for ping display (all transports)
        _rttTracker ??= new RttTracker();

        if (_requiresSequencing) {
            _congestionManager ??= new CongestionManager<TOutgoing, TPacketId>(this, _rttTracker);
        }

        if (RequiresReliability) {
            _reliabilityManager ??= new ReliabilityManager<TOutgoing, TPacketId>(this, _rttTracker);
        }
    }

    /// <summary>
    /// Start the update manager. This will start the send thread and heartbeat timer.
    /// </summary>
    public void StartUpdates() {
        _lastReceiveTime = DateTime.UtcNow;

        // The thread gets its own token, so it never reads a source that a later start replaced
        var cancellationTokenSource = new CancellationTokenSource();
        _cancellationTokenSource = cancellationTokenSource;
        _sendThread = new Thread(() => SendLoop(cancellationTokenSource.Token)) {
            IsBackground = true,
            Name = "SSMP Send Loop",
            Priority = ThreadPriority.Normal
        };
        _sendThread.Start();
        Volatile.Write(ref _isUpdating, 1);
    }

    /// <summary>
    /// Stop sending the periodic UDP update packets after sending the current one.
    /// </summary>
    public void StopUpdates() {
        // Atomically claim the teardown so concurrent callers cannot both run it
        if (Interlocked.Exchange(ref _isUpdating, 0) == 0) {
            return;
        }

        Logger.Debug("Stopping UDP updates, sending last packet");
        var sendThread = _sendThread;
        _cancellationTokenSource?.Cancel();

        if (Thread.CurrentThread == sendThread) {
            // Already on the send thread (e.g. from the timeout event), so flush here, before the caller tears down
            // the transport
            FlushFinalPacket();
        } else {
            // The send thread flushes the final packet as it exits. Waited for without a limit, because this update
            // manager is reused for the next connection, which a thread that is still running would interfere with
            sendThread?.Join();
        }

        _sendThread = null;
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;
    }

    /// <summary>
    /// Resets the update manager state, clearing queues and sequences.
    /// </summary>
    public void Reset() {
        StopUpdates();

        lock (Lock) {
            _sequenceTracker.Reset();
            _localSequence = 0;
            CurrentUpdatePacket = new TOutgoing();
            CurrentSendRate = CongestionManager<TOutgoing, TPacketId>.HighSendRate;
            ClearPendingData();

            RecreateManagers();
        }
    }

    /// <summary>
    /// Reset the RTT tracker and replace the reliability and congestion managers with fresh ones. Must be called while
    /// holding <see cref="Lock"/>.
    /// </summary>
    private void RecreateManagers() {
        if (_rttTracker == null) return;

        _rttTracker.Reset();

        if (RequiresReliability) {
            _reliabilityManager = new ReliabilityManager<TOutgoing, TPacketId>(this, _rttTracker);
        }

        if (_requiresSequencing) {
            _congestionManager = new CongestionManager<TOutgoing, TPacketId>(this, _rttTracker);
        }
    }

    #endregion

    #region Sending

    /// <summary>
    /// Precision loop running on a dedicated thread to send updates at regular intervals.
    /// Uses ManualResetEventSlim for efficient waiting with cancellation support.
    /// </summary>
    /// <param name="token">The token that stops this run of the send loop.</param>
    private void SendLoop(CancellationToken token) {
        var stopwatch = Stopwatch.StartNew();
        var nextSendTime = stopwatch.ElapsedMilliseconds;
        using var waitHandle = new ManualResetEventSlim(false);

        while (!token.IsCancellationRequested) {
            try {
                if (!WaitForNextSend(stopwatch, ref nextSendTime, waitHandle, token)) {
                    break;
                }

                if (HasTimedOut()) {
                    TimeoutEvent?.Invoke();

                    // Stop sending and checking, so the event fires once. Its handler stops the updates, maybe later
                    // from another thread, and the final packet is sent below once that happens
                    if (!token.IsCancellationRequested) {
                        token.WaitHandle.WaitOne();
                    }

                    break;
                }

                // Send Packet
                CreateAndSendPacket();

                // Calculate next target time
                // Add CurrentSendRate to preserve cadence and avoid drift
                nextSendTime += CurrentSendRate;
            } catch (Exception e) {
                Logger.Error($"Critical error in SendLoop: {e}");
                // If an error occurs, we still advance the target time to maintain cadence.
                nextSendTime += CurrentSendRate;
            }
        }

        // A StopUpdates from another thread waits for this thread before it lets go of it, so this is still the send
        // thread. After a StopUpdates on this thread, which already sent the final packet, it is not, and the update
        // manager may already belong to the next connection
        if (Volatile.Read(ref _sendThread) == Thread.CurrentThread) {
            FlushFinalPacket();
        }
    }

    /// <summary>
    /// Wait until the next packet is due. If the loop fell far behind, e.g. after a system freeze, the schedule is
    /// moved to now instead of sending a burst of packets to catch up.
    /// </summary>
    /// <param name="stopwatch">The stopwatch that times the send loop.</param>
    /// <param name="nextSendTime">The time in milliseconds at which the next packet is due.</param>
    /// <param name="waitHandle">The handle to wait on.</param>
    /// <param name="token">The token that cancels the wait.</param>
    /// <returns>True if the next packet is due; false if the wait was cancelled.</returns>
    private static bool WaitForNextSend(
        Stopwatch stopwatch,
        ref long nextSendTime,
        ManualResetEventSlim waitHandle,
        CancellationToken token
    ) {
        // How far the loop may fall behind before it stops catching up
        const long maxLagMillis = 500;

        var currentTime = stopwatch.ElapsedMilliseconds;
        if (currentTime > nextSendTime + maxLagMillis) {
            nextSendTime = currentTime;
        }

        var waitTime = nextSendTime - currentTime;
        if (waitTime <= 0) return true;

        try {
            waitHandle.Wait((int) waitTime, token);
            return true;
        } catch (OperationCanceledException) {
            return false;
        }
    }

    /// <summary>
    /// Whether nothing was received for longer than <see cref="ConnectionTimeout"/>.
    /// </summary>
    private bool HasTimedOut() {
        // We use DateTime.UtcNow which is consistent with _lastReceiveTime
        return (DateTime.UtcNow - _lastReceiveTime).TotalMilliseconds > ConnectionTimeout;
    }

    /// <summary>
    /// Send the current packet one last time while stopping, so data queued just before stopping (such as a
    /// disconnect) still goes out. Errors are logged, since the connection is going away.
    /// </summary>
    private void FlushFinalPacket() {
        try {
            CreateAndSendPacket();
        } catch (Exception e) {
            Logger.Error($"Could not send the final packet: {e}");
        }
    }

    /// <summary>
    /// Creates an update packet with current data and sends it through the transport.
    /// For UDP/HolePunch: handles sequence numbers, ACK fields, and congestion management.
    /// For Steam: bypasses reliability features and sends packet directly.
    /// Automatically fragments packets that exceed MTU size.
    /// </summary>
    private void CreateAndSendPacket() {
        if (!TryTakeCurrentPacket(out var rawPacket, out var packetToSend, out var sequence)) return;

        TrackSentPacket(sequence, packetToSend);
        SendWithFragmentation(rawPacket, packetToSend.ContainsReliableData);
    }

    /// <summary>
    /// Finalize the current update packet into raw bytes and replace it with a new, empty one.
    /// </summary>
    /// <param name="rawPacket">The raw bytes of the packet.</param>
    /// <param name="packet">The finalized packet, kept for re-sending its reliable data if it gets lost.</param>
    /// <param name="sequence">The sequence number the packet was sent with.</param>
    /// <returns>True if the packet was created; false if creating it failed.</returns>
    private bool TryTakeCurrentPacket(out Packet.Packet rawPacket, out TOutgoing packet, out ushort sequence) {
        lock (Lock) {
            PrepareCurrentPacket();

            packet = CurrentUpdatePacket;
            sequence = _localSequence;
            if (!TryCreateRawPacket(packet, out rawPacket)) return false;

            CurrentUpdatePacket = new TOutgoing();

            // Increment the sequence under the same lock that stamped it, so concurrent senders (send loop, slice
            // packets, final flush) never reuse it. For Steam it is only used for RTT tracking.
            _localSequence++;
            return true;
        }
    }

    /// <summary>
    /// Stamp the given packet with sequence and ACK data when the transport requires it, and serialize it. Must be
    /// called while holding <see cref="Lock"/>.
    /// </summary>
    /// <param name="packet">The packet to serialize.</param>
    /// <param name="rawPacket">The raw bytes of the packet.</param>
    /// <returns>True if the packet was created; false if creating it failed.</returns>
    private bool TryCreateRawPacket(TOutgoing packet, out Packet.Packet rawPacket) {
        rawPacket = new Packet.Packet();

        // Transports requiring sequencing: Configure sequence and ACK data
        if (_requiresSequencing) {
            StampPacket(packet);
        }

        try {
            packet.CreatePacket(rawPacket);
            return true;
        } catch (Exception e) {
            Logger.Error($"Failed to create packet: {e}");
            return false;
        }
    }

    /// <summary>
    /// Track the send time of a sent packet for RTT measurement, and its reliable data for re-sending if it gets lost.
    /// </summary>
    /// <param name="sequence">The sequence number the packet was sent with.</param>
    /// <param name="packet">The sent packet.</param>
    private void TrackSentPacket(ushort sequence, TOutgoing packet) {
        // Track send time for RTT measurement (all transports)
        _rttTracker?.OnSendPacket(sequence);

        // Transports requiring sequencing: reliability tracking
        if (_requiresSequencing && RequiresReliability) {
            _reliabilityManager!.OnSendPacket(sequence, packet);
        }
    }

    /// <summary>
    /// Stamps the given packet with the next local sequence number, the last received remote sequence number and the
    /// ACK field. Only used for UDP/HolePunch transports. Must be called while holding <see cref="Lock"/>.
    /// </summary>
    /// <param name="packet">The packet to stamp.</param>
    private void StampPacket(TOutgoing packet) {
        packet.Sequence = _localSequence;
        packet.Ack = _sequenceTracker.RemoteSequence;
        _sequenceTracker.FillAckField(packet.AckField);
    }

    /// <summary>
    /// Sends a slice packet immediately, bypassing the gameplay send loop.
    /// </summary>
    private void SendSlicePacket(TOutgoing slicePacket) {
        Packet.Packet rawPacket;
        lock (Lock) {
            if (!TryCreateRawPacket(slicePacket, out rawPacket)) return;

            if (_requiresSequencing) {
                _localSequence++;
            }
        }

        SendPacket(rawPacket, slicePacket.ContainsReliableData);
    }

    /// <summary>
    /// Resend the given packet that was (supposedly) lost by adding data that needs to be reliable to the
    /// current update packet.
    /// </summary>
    /// <param name="lostPacket">The packet instance that was lost.</param>
    public void ResendReliableData(TOutgoing lostPacket) {
        // Transports with built-in reliability (e.g., Steam P2P) don't need app-level resending
        if (!RequiresReliability) {
            return;
        }

        lock (Lock) {
            CurrentUpdatePacket.SetLostReliableData(lostPacket);
        }
    }

    /// <summary>
    /// Enqueues a packet to be sent reliably as a chunk to the destination.
    /// </summary>
    /// <param name="packet">The packet to send.</param>
    public void SendChunkPacket(Packet.Packet packet) => EnqueueChunkPacketAction?.Invoke(packet);

    #endregion

    #region Receiving

    /// <summary>
    /// Callback method for when a packet is received.
    /// </summary>
    /// <param name="packet">The received packet.</param>
    /// <typeparam name="TIncoming">The type of the incoming packet.</typeparam>
    /// <typeparam name="TOtherPacketId">The packet ID type of the incoming packet.</typeparam>
    public void OnReceivePacket<TIncoming, TOtherPacketId>(TIncoming packet)
        where TIncoming : UpdatePacket<TOtherPacketId>
        where TOtherPacketId : Enum {
        // Reset the connection timeout timer
        _lastReceiveTime = DateTime.UtcNow;

        // For Steam (no sequencing): Estimate RTT by completing the round-trip for last sent sequence.
        // Note: _localSequence is post-incremented when a packet is stamped, so the last sequence
        // that was tracked via OnSendPacket is (_localSequence - 1).
        if (!_requiresSequencing) {
            _rttTracker?.OnAckReceived((ushort) (_localSequence - 1));
            return;
        }

        // Transports requiring sequencing: Handle congestion, sequence tracking, and deduplication
        ProcessAcks(packet.Ack, packet.AckField);
        _congestionManager?.OnReceivePacket();
        TrackReceivedSequence<TIncoming, TOtherPacketId>(packet);
    }

    /// <summary>
    /// Notify the RTT tracker and reliability manager of every sequence number the remote peer acknowledged: the
    /// latest one and the ones set in the ACK field.
    /// </summary>
    /// <param name="ack">The latest sequence number the remote peer received.</param>
    /// <param name="ackField">Bit i indicates whether the remote peer received sequence (ack - i - 1).</param>
    private void ProcessAcks(ushort ack, bool[] ackField) {
        NotifyAckReceived(ack);

        for (ushort i = 0; i < ConnectionManager.AckSize; i++) {
            if (ackField[i]) {
                NotifyAckReceived((ushort) (ack - i - 1));
            }
        }
    }

    /// <summary>
    /// Record the sequence number of the received packet for acknowledging it, and drop resend data in it that
    /// already arrived in an earlier packet.
    /// </summary>
    /// <param name="packet">The received packet.</param>
    /// <typeparam name="TIncoming">The type of the incoming packet.</typeparam>
    /// <typeparam name="TOtherPacketId">The packet ID type of the incoming packet.</typeparam>
    private void TrackReceivedSequence<TIncoming, TOtherPacketId>(TIncoming packet)
        where TIncoming : UpdatePacket<TOtherPacketId>
        where TOtherPacketId : Enum {
        var sequence = packet.Sequence;

        lock (Lock) {
            // Add sequence to received set and manage window size
            _sequenceTracker.AddReceived(sequence);

            // Check for duplicate resend data against the received sequences
            packet.DropDuplicateResendData(_sequenceTracker.ReceivedSequences);

            _sequenceTracker.UpdateRemoteSequence(sequence);
        }
    }

    /// <summary>
    /// Notifies RTT tracker and reliability manager that an ACK was received for the given sequence.
    /// </summary>
    /// <param name="sequence">The acknowledged sequence number.</param>
    private void NotifyAckReceived(ushort sequence) {
        _rttTracker?.OnAckReceived(sequence);
        _reliabilityManager?.OnAckReceived(sequence);
    }

    #endregion

    #region Subclass hooks

    /// <summary>
    /// Hook called while holding <see cref="Lock"/> right before the current packet is finalized and sent.
    /// Subclasses can move deferred data into <see cref="CurrentUpdatePacket"/> here.
    /// </summary>
    protected virtual void PrepareCurrentPacket() {
    }

    /// <summary>
    /// Hook called while holding <see cref="Lock"/> when the update manager is reset. Subclasses should drop any
    /// deferred data that was not yet moved into a packet.
    /// </summary>
    protected virtual void ClearPendingData() {
    }

    #endregion
}
