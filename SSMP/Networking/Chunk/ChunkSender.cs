// ReSharper disable InconsistentlySynchronizedField

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SSMP.Logging;
using SSMP.Networking.Packet.Data;

namespace SSMP.Networking.Chunk;

/// <summary>
/// Delegate for setting slice data in an update manager.
/// </summary>
/// <param name="chunkId">The ID of the chunk.</param>
/// <param name="sliceId">The ID of the slice.</param>
/// <param name="numSlices">The number of slices in the chunk.</param>
/// <param name="data">The slice data.</param>
internal delegate void SetSliceDataDelegate(byte chunkId, ushort sliceId, ushort numSlices, byte[] data);

/// <summary>
/// Class that processes and manages chunks by sending slices of those chunks and receiving acknowledgements for those
/// slices. Uses delegate injection instead of inheritance for flexibility.
/// </summary>
internal sealed class ChunkSender : IDisposable {
    /// <summary>
    /// The number of milliseconds to wait before re-sending a slice.
    /// </summary>
    private const int WaitMillisResendSlice = 100;

    /// <summary>
    /// The maximum number of slices that may be in-flight for a chunk at once.
    /// </summary>
    private const int MaxInFlightSlices = 64;

    /// <summary>
    /// The maximum number of chunk bytes that may be in-flight at once.
    /// </summary>
    private const int MaxInFlightBytes = 64 * 1024;

    /// <summary>
    /// Blocking collection of packets that need to be sent as chunks.
    /// </summary>
    private readonly BlockingCollection<Packet.Packet> _toSendPackets;

    /// <summary>
    /// Lock object for synchronizing access to shared sender state.
    /// </summary>
    private readonly object _stateLock = new();

    /// <summary>
    /// Lock object for synchronizing thread and cancellation token lifecycle (Start/Stop).
    /// </summary>
    private readonly object _lifecycleLock = new();

    /// <summary>
    /// Boolean array where each value indicates whether the slice of the same index was acknowledged.
    /// Allocated dynamically for the current chunk.
    /// </summary>
    private bool[]? _acked;

    /// <summary>
    /// Reference to the active chunk's bytes. Stored only during active sending.
    /// </summary>
    private byte[]? _currentChunkData;

    /// <summary>
    /// Manual reset event that is used for its wait handle to time when to send the next slice.
    /// </summary>
    private readonly ManualResetEventSlim _sliceWaitHandle;

    /// <summary>
    /// Whether we are currently sending a chunk. If we are not sending anything, we ignore incoming chunk
    /// acknowledgements.
    /// </summary>
    private bool _isSending;

    /// <summary>
    /// The ID of the chunk we are currently sending.
    /// </summary>
    private byte _chunkId;

    /// <summary>
    /// The size of the chunk we are currently sending.
    /// </summary>
    private int _chunkSize;

    /// <summary>
    /// The number of slices of the chunk we are currently sending.
    /// </summary>
    private int _numSlices;

    /// <summary>
    /// The number of acknowledged slices in the currently sending chunk.
    /// </summary>
    private int _numAckedSlices;

    /// <summary>
    /// The number of packets enqueued for sending. Synchronized under stateLock to prevent unsynchronized concurrent
    /// collection warning.
    /// </summary>
    private int _queuedPacketsCount;

    /// <summary>
    /// Flag indicating whether this chunk sender has been disposed.
    /// </summary>
    private bool _isDisposed;

    /// <summary>
    /// The ID of the slice we are currently sending.
    /// </summary>
    private int _currentSliceId;

    /// <summary>
    /// Array of timestamps (from <see cref="Stopwatch.GetTimestamp"/>) representing when the slice of the same index
    /// was last sent. Used to enforce resend pacing.
    /// Allocated dynamically for the current chunk.
    /// </summary>
    private long[]? _sliceLastSentTicks;

    /// <summary>
    /// Boolean array indicating whether a slice is currently in-flight.
    /// </summary>
    private bool[]? _sliceInFlight;

    /// <summary>
    /// Lengths of all slices in the current chunk.
    /// </summary>
    private int[]? _sliceLengths;

    /// <summary>
    /// Number of slices currently in-flight.
    /// </summary>
    private int _numInFlightSlices;

    /// <summary>
    /// Number of bytes currently in-flight.
    /// </summary>
    private int _numInFlightBytes;

    /// <summary>
    /// Cancellation token source for cancelling the send task.
    /// </summary>
    private CancellationTokenSource? _sendTaskTokenSource;

    /// <summary>
    /// Reference to the active sender thread.
    /// </summary>
    private Thread? _senderThread;

    /// <summary>
    /// A sender thread that was stopped but may not have exited yet. A new sender thread is only started after it
    /// exited, because both threads would share the sending state. Guarded by <see cref="_lifecycleLock"/>.
    /// </summary>
    private Thread? _stoppingThread;

    /// <summary>
    /// Callbacks from <see cref="FinishSendingData"/> that wait for the sender to go idle. Each is invoked once.
    /// Guarded by <see cref="_stateLock"/>.
    /// </summary>
    private readonly List<Action> _finishCallbacks = [];

    /// <summary>
    /// Delegate for setting slice data in the update manager.
    /// </summary>
    private readonly SetSliceDataDelegate _setSliceData;

    /// <summary>
    /// Construct the chunk sender with the delegate for setting slice data.
    /// </summary>
    /// <param name="setSliceData">Delegate to call when sending slice data.</param>
    public ChunkSender(SetSliceDataDelegate setSliceData) {
        _setSliceData = setSliceData ?? throw new ArgumentNullException(nameof(setSliceData));

        _toSendPackets = new BlockingCollection<Packet.Packet>();
        _sliceWaitHandle = new ManualResetEventSlim();
    }

    #region Lifecycle

    /// <summary>
    /// Start the chunk sender by starting the thread that manages the chunk sending. A sender thread that is still
    /// running is stopped first.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the ChunkSender has been disposed.</exception>
    public void Start() {
        StopSenderThread();
        StartSenderThread();
    }

    /// <summary>
    /// Stop the chunk sender by cancelling the send task.
    /// </summary>
    public void Stop() {
        StopSenderThread();
    }

    /// <summary>
    /// Dispose of the chunk sender and its owned disposable resources.
    /// </summary>
    public void Dispose() {
        lock (_lifecycleLock) {
            lock (_stateLock) {
                if (_isDisposed) return;

                // Marked first, so a concurrent Start cannot start a thread after the sender is stopped below
                _isDisposed = true;
            }
        }

        StopSenderThread();

        _toSendPackets.Dispose();
        _sliceWaitHandle.Dispose();
    }

    /// <summary>
    /// Throw if this chunk sender has been disposed. Must be called while holding <see cref="_lifecycleLock"/>.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the ChunkSender has been disposed.</exception>
    private void ThrowIfDisposed() {
        lock (_stateLock) {
            if (_isDisposed) {
                throw new ObjectDisposedException(nameof(ChunkSender), "Cannot start a disposed ChunkSender.");
            }
        }
    }

    /// <summary>
    /// Start a new sender thread with a new cancellation token and a clean state, once a previous sender thread
    /// that is still stopping has exited.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the ChunkSender has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown if called from the sender thread that is stopping.
    /// </exception>
    private void StartSenderThread() {
        while (true) {
            Thread? stoppingThread;

            lock (_lifecycleLock) {
                ThrowIfDisposed();

                // A concurrent Start already started a thread
                if (_senderThread != null) return;

                stoppingThread = _stoppingThread;
                if (stoppingThread is not { IsAlive: true }) {
                    // No other sender thread runs anymore, so the state can be reset and handed to a new one
                    _stoppingThread = null;
                    Reset();
                    CreateSenderThread();
                    return;
                }
            }

            if (stoppingThread == Thread.CurrentThread) {
                throw new InvalidOperationException("Cannot start the chunk sender from its own sender thread.");
            }

            // Waited outside the lock: the stopping thread may need the lock to finish, e.g. to stop from a finish
            // callback
            stoppingThread.Join();
        }
    }

    /// <summary>
    /// Create and start the sender thread with a new cancellation token. Must be called while holding
    /// <see cref="_lifecycleLock"/>.
    /// </summary>
    private void CreateSenderThread() {
        _sendTaskTokenSource = new CancellationTokenSource();

        var token = _sendTaskTokenSource.Token;
        _senderThread = new Thread(() => StartSends(token)) {
            IsBackground = true,
            Name = "SSMP Chunk Sender Thread"
        };
        _senderThread.Start();
    }

    /// <summary>
    /// Cancel the sender thread, wait for it to exit unless called from it, and reset the state to a clean slate once
    /// it has exited. Also waits for a thread that an earlier, concurrent call is still stopping.
    /// </summary>
    private void StopSenderThread() {
        Thread? threadToWaitFor;
        CancellationTokenSource? tokenSource;

        lock (_lifecycleLock) {
            tokenSource = _sendTaskTokenSource;
            _sendTaskTokenSource = null;

            // Remembered until it exits, so a Start or a second Stop in the meantime waits for it as well
            if (_senderThread != null) {
                _stoppingThread = _senderThread;
                _senderThread = null;
            }

            threadToWaitFor = _stoppingThread;
        }

        tokenSource?.Cancel();

        // Joined outside the lock: the sender thread can call Stop itself from a finish callback, which needs the
        // lock, so joining while holding it could deadlock
        if (threadToWaitFor != null && threadToWaitFor != Thread.CurrentThread) {
            threadToWaitFor.Join();
        }

        tokenSource?.Dispose();

        lock (_lifecycleLock) {
            // Only reset once no sender thread uses the state: not if a concurrent Start already started a new one,
            // and not while the stopped thread is still running (when it stops itself from a finish callback, the
            // next Start resets instead)
            if (_senderThread == null && _stoppingThread is not { IsAlive: true }) {
                _stoppingThread = null;
                Reset();
            }
        }
    }

    /// <summary>
    /// Reset the chunk sender variables to their default values.
    /// </summary>
    private void Reset() {
        lock (_stateLock) {
            // The packet queue is already disposed, and nothing will run on this sender again
            if (_isDisposed) return;

            _isSending = false;
            _chunkId = 0;
            _chunkSize = 0;
            _numSlices = 0;
            _numAckedSlices = 0;
            _queuedPacketsCount = 0;
            _currentSliceId = 0;

            ReleaseArrays();
            _currentChunkData = null;
            _finishCallbacks.Clear();

            // Clear the blocking collection under stateLock to prevent concurrent enqueue desynchronization
            while (_toSendPackets.TryTake(out _)) {
            }
        }
    }

    #endregion

    #region Public sending API

    /// <summary>
    /// Call the given callback once the send queue is empty and no chunk is being sent. This does not guarantee that
    /// everything was delivered: it also happens after a chunk was abandoned because a slice failed to send.
    /// </summary>
    /// <param name="callback">The callback to invoke.</param>
    public void FinishSendingData(Action callback) {
        lock (_stateLock) {
            // Still sending, so the sender thread invokes it once it goes idle
            if (_isSending || _queuedPacketsCount > 0) {
                _finishCallbacks.Add(callback);
                return;
            }
        }

        callback.Invoke();
    }

    /// <summary>
    /// Enqueue a packet to be sent as a chunk.
    /// </summary>
    /// <param name="packet">The packet to send.</param>
    /// <exception cref="ArgumentNullException">Thrown if the packet is null.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the ChunkSender has been disposed.</exception>
    public void EnqueuePacket(Packet.Packet packet) {
        if (packet == null) {
            throw new ArgumentNullException(nameof(packet), "Cannot enqueue a null packet.");
        }

        lock (_stateLock) {
            if (_isDisposed) {
                throw new ObjectDisposedException(
                    nameof(ChunkSender), "Cannot enqueue packets to a disposed ChunkSender."
                );
            }

            _queuedPacketsCount++;
            _toSendPackets.Add(packet);
        }
    }

    /// <summary>
    /// Process received slice acknowledgement data for the chunk that is currently being sent, and wake the send loop
    /// if any slice was newly acknowledged.
    /// </summary>
    /// <param name="sliceAckData">The received slice acknowledgement data.</param>
    public void ProcessReceivedData(SliceAckData sliceAckData) {
        lock (_stateLock) {
            // Ignore acks while idle, and acks for another chunk
            if (_isDisposed || !_isSending || _acked == null ||
                _chunkId != sliceAckData.ChunkId || _numSlices != sliceAckData.NumSlices) {
                return;
            }

            var newAckProcessed = false;
            for (var sliceId = 0; sliceId < _numSlices; sliceId++) {
                if (sliceAckData.Acked[sliceId]) {
                    newAckProcessed |= AcknowledgeSlice(sliceId);
                }
            }

            if (newAckProcessed) {
                _sliceWaitHandle.Set();
            }
        }
    }

    /// <summary>
    /// Mark the given slice as acknowledged and take it out of flight. Must be called while holding
    /// <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="sliceId">The ID of the acknowledged slice.</param>
    /// <returns>True if the slice was newly acknowledged; false if it already was.</returns>
    private bool AcknowledgeSlice(int sliceId) {
        if (_acked![sliceId]) return false;

        _acked[sliceId] = true;
        _numAckedSlices += 1;

        if (_sliceInFlight != null && _sliceInFlight[sliceId]) {
            _sliceInFlight[sliceId] = false;
            _numInFlightSlices -= 1;
            if (_sliceLengths != null) {
                _numInFlightBytes -= _sliceLengths[sliceId];
            }
        }

        return true;
    }

    #endregion

    #region Sender thread

    /// <summary>
    /// Start the sending process with the given cancellation token.
    /// We block on the collection to take a new packet to start sending. Once a packet is taken from the collection,
    /// we calculate the chunk size and number of slices that we need to send. Then, we go over the slices in
    /// ascending order and send one with a given delay between each slice. Each slice that is acknowledged already
    /// is skipped in the sending order. If we have already sent a given slice less than a certain threshold ago, we
    /// also skip sending it. Once all slices have been acknowledged, we go back to blocking on the collection to wait
    /// for a new chunk to send.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token for cancelling the sending process.</param>
    private void StartSends(CancellationToken cancellationToken) {
        try {
            while (!cancellationToken.IsCancellationRequested) {
                InvokeFinishCallbacks(TakeFinishCallbacksIfIdle());

                // A finish callback can stop or dispose this sender, which also disposes the packet queue
                if (cancellationToken.IsCancellationRequested) {
                    break;
                }

                if (!TryTakeNextPacket(cancellationToken, out var packet)) {
                    continue;
                }

                if (!TryPrepareChunkForSending(packet)) {
                    continue;
                }

                RunSliceSendLoop(cancellationToken);

                if (cancellationToken.IsCancellationRequested) {
                    break;
                }

                AdvanceToNextChunk();
            }
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // Stopping, nothing to report
        } catch (Exception ex) {
            Logger.Error($"Fatal error in SSMP Chunk Sender background thread: {ex.Message}\n{ex.StackTrace}");
        } finally {
            lock (_stateLock) {
                ReleaseArrays();
            }
        }
    }

    /// <summary>
    /// If there are no packets currently queued, take the waiting <see cref="FinishSendingData"/> callbacks, since the
    /// sender has gone idle.
    /// </summary>
    /// <returns>The callbacks to invoke, or an empty array if the sender is not idle or none are waiting.</returns>
    private Action[] TakeFinishCallbacksIfIdle() {
        lock (_stateLock) {
            if (_queuedPacketsCount > 0 || _finishCallbacks.Count == 0) return [];

            var callbacks = _finishCallbacks.ToArray();
            _finishCallbacks.Clear();
            return callbacks;
        }
    }

    /// <summary>
    /// Invoke the given finish callbacks. A throwing callback is logged, so it cannot kill the sender thread.
    /// </summary>
    /// <param name="callbacks">The callbacks to invoke.</param>
    private static void InvokeFinishCallbacks(Action[] callbacks) {
        foreach (var callback in callbacks) {
            try {
                callback.Invoke();
            } catch (Exception ex) {
                Logger.Error($"Error in chunk sender finish callback: {ex}");
            }
        }
    }

    /// <summary>
    /// Blocks on <see cref="_toSendPackets"/> until a packet is available or the token is cancelled.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the blocking take.</param>
    /// <param name="packet">The packet taken from the queue, if successful.</param>
    /// <returns>False if the take was cancelled before a packet became available.</returns>
    private bool TryTakeNextPacket(CancellationToken cancellationToken, out Packet.Packet packet) {
        try {
            packet = _toSendPackets.Take(cancellationToken);
            return true;
        } catch (OperationCanceledException) {
            packet = null!;
            return false;
        }
    }

    /// <summary>
    /// Serializes the packet and starts sending it as the current chunk. Takes the packet off the queue count in
    /// every case, also when it is rejected.
    /// </summary>
    /// <param name="packet">The packet to prepare for chunked sending.</param>
    /// <returns>True if the chunk is ready to send; false if it was rejected or failed to serialize.</returns>
    private bool TryPrepareChunkForSending(Packet.Packet packet) {
        var chunkData = SerializeChunk(packet);
        var isValid = chunkData != null && IsValidChunkSize(chunkData.Length);

        lock (_stateLock) {
            // Taking the packet off the queue count and starting the chunk happen together, so FinishSendingData
            // never sees the sender as idle in between
            _queuedPacketsCount--;
            if (isValid) {
                isValid = TryBeginChunk(chunkData!);
            }
        }

        return isValid;
    }

    /// <summary>
    /// Serialize the given packet into the raw bytes of a chunk.
    /// </summary>
    /// <param name="packet">The packet to serialize.</param>
    /// <returns>The raw bytes, or null if serialization failed.</returns>
    private static byte[]? SerializeChunk(Packet.Packet packet) {
        try {
            return packet.ToArray();
        } catch (Exception ex) {
            Logger.Error($"Error serializing packet for chunk sending: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Check whether a chunk of the given size can be sent, logging why not if it cannot.
    /// </summary>
    /// <param name="chunkSize">The size of the chunk in bytes.</param>
    /// <returns>True if the chunk is neither empty nor larger than the maximum chunk size.</returns>
    private static bool IsValidChunkSize(int chunkSize) {
        switch (chunkSize) {
            case 0:
                Logger.Error("Cannot send an empty chunk packet.");
                return false;
            case > ConnectionManager.MaxChunkSize:
                Logger.Error($"Could not send packet that exceeds max chunk size: {chunkSize}");
                return false;
            default:
                return true;
        }
    }

    /// <summary>
    /// Start the given chunk, cleaning up and logging if that fails so the sender thread can go on with the next
    /// chunk. Must be called while holding <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="chunkData">The raw bytes of the chunk.</param>
    /// <returns>True if the chunk was started; false if starting it failed.</returns>
    private bool TryBeginChunk(byte[] chunkData) {
        try {
            BeginChunk(chunkData);
            return true;
        } catch (Exception ex) {
            Logger.Error($"Error preparing chunk for sending: {ex.Message}");
            ReleaseArrays();
            _currentChunkData = null;
            _isSending = false;
            return false;
        }
    }

    /// <summary>
    /// Initializes the per-chunk sending state for the given data. Must be called while holding
    /// <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="chunkData">The raw bytes of the chunk.</param>
    private void BeginChunk(byte[] chunkData) {
        _currentChunkData = chunkData;
        _chunkSize = chunkData.Length;
        _numSlices = (_chunkSize + ConnectionManager.MaxSliceSize - 1) / ConnectionManager.MaxSliceSize;
        _isSending = true;

        _numAckedSlices = 0;
        _numInFlightSlices = 0;
        _numInFlightBytes = 0;
        _currentSliceId = 0;

        RentSliceArrays();
    }

    /// <summary>
    /// Rent and clear the per-slice ack, pacing and in-flight arrays for the current chunk, and fill the slice length
    /// table. Must be called while holding <see cref="_stateLock"/>.
    /// </summary>
    private void RentSliceArrays() {
        _acked = ArrayPool<bool>.Shared.Rent(_numSlices);
        _sliceLastSentTicks = ArrayPool<long>.Shared.Rent(_numSlices);
        _sliceInFlight = ArrayPool<bool>.Shared.Rent(_numSlices);
        _sliceLengths = ArrayPool<int>.Shared.Rent(_numSlices);
        Array.Clear(_acked, 0, _numSlices);
        Array.Clear(_sliceLastSentTicks, 0, _numSlices);
        Array.Clear(_sliceInFlight, 0, _numSlices);

        // Every slice is the maximum size, except the last one which holds the remainder
        for (var sliceId = 0; sliceId < _numSlices; sliceId++) {
            _sliceLengths[sliceId] = System.Math.Min(
                ConnectionManager.MaxSliceSize,
                _chunkSize - sliceId * ConnectionManager.MaxSliceSize
            );
        }
    }

    /// <summary>
    /// Repeatedly sends the next due slice of the current chunk, pacing resends and waiting between attempts, until
    /// every slice has been acknowledged, a slice fails to send, or the token is cancelled.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel sending and the inter-slice wait.</param>
    private void RunSliceSendLoop(CancellationToken cancellationToken) {
        while (!cancellationToken.IsCancellationRequested) {
            _sliceWaitHandle.Reset();

            switch (GetNextSliceStep(out var waitMillis)) {
                case SliceStep.Done:
                    return;
                case SliceStep.Send:
                    if (!TrySendNextSlice(cancellationToken)) return;
                    break;
                case SliceStep.Wait:
                    if (!WaitForSliceUpdate(waitMillis, cancellationToken)) return;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(SliceStep), "Unknown slice step");
            }
        }
    }

    /// <summary>
    /// Send the slice at <see cref="_currentSliceId"/>. A slice that fails to send abandons the chunk, so one bad
    /// slice cannot keep the sender retrying forever.
    /// </summary>
    /// <param name="cancellationToken">The token of the sender thread, to tell stopping apart from errors.</param>
    /// <returns>True if the slice was sent; false if the chunk should be abandoned.</returns>
    private bool TrySendNextSlice(CancellationToken cancellationToken) {
        try {
            SendNextSlice();
            return true;
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // Stopping, which ends the send loop anyway
            return false;
        } catch (Exception ex) {
            Logger.Error($"Failed to send chunk slice, abandoning chunk: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Wait until an acknowledgement arrives, the given time passes, or the token is cancelled.
    /// </summary>
    /// <param name="waitMillis">The maximum time to wait in milliseconds, or <see cref="Timeout.Infinite"/>.</param>
    /// <param name="cancellationToken">Token to cancel the wait.</param>
    /// <returns>True if the wait ended normally; false if it was cancelled.</returns>
    private bool WaitForSliceUpdate(int waitMillis, CancellationToken cancellationToken) {
        try {
            _sliceWaitHandle.Wait(waitMillis, cancellationToken);
            return true;
        } catch (OperationCanceledException) {
            return false;
        }
    }

    /// <summary>
    /// Advances to the next chunk ID and releases all per-chunk sending state now that the current chunk has
    /// finished sending (fully acknowledged) or was abandoned after a send failure. Must only be called when not
    /// cancelled.
    /// </summary>
    private void AdvanceToNextChunk() {
        lock (_stateLock) {
            _chunkId += 1;
            ReleaseArrays();
            _currentChunkData = null;
            _isSending = false;
        }
    }

    /// <summary>
    /// Send the slice at <see cref="_currentSliceId"/> to the update manager.
    /// </summary>
    private void SendNextSlice() {
        if (TakeSliceToSend() is not { } slice) return;

        _setSliceData.Invoke(slice.ChunkId, slice.SliceId, slice.NumSlices, slice.Data);
    }

    /// <summary>
    /// Copy the slice at <see cref="_currentSliceId"/> out of the current chunk and mark it as sent.
    /// </summary>
    /// <returns>The slice to send, or null if the chunk was released.</returns>
    private OutgoingSlice? TakeSliceToSend() {
        lock (_stateLock) {
            if (_currentChunkData == null || _sliceLengths == null) return null;

            var sliceId = _currentSliceId;
            var sliceLength = _sliceLengths[sliceId];
            var data = new byte[sliceLength];
            Array.Copy(_currentChunkData, sliceId * ConnectionManager.MaxSliceSize, data, 0, sliceLength);

            MarkSliceSent(sliceId, sliceLength);
            return new OutgoingSlice(_chunkId, (ushort) sliceId, (ushort) _numSlices, data);
        }
    }

    /// <summary>
    /// Mark the given slice as in flight and record when it was sent, for pacing its resend. Must be called while
    /// holding <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="sliceId">The ID of the sent slice.</param>
    /// <param name="sliceLength">The length of the sent slice in bytes.</param>
    private void MarkSliceSent(int sliceId, int sliceLength) {
        if (_sliceInFlight != null && !_sliceInFlight[sliceId]) {
            _sliceInFlight[sliceId] = true;
            _numInFlightSlices += 1;
            _numInFlightBytes += sliceLength;
        }

        _sliceLastSentTicks?[sliceId] = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Find out what the send loop should do next. Iterates over the slice IDs after the current one until it finds a
    /// slice that is not yet acknowledged and is either due for a resend, or new and fits in the in-flight window.
    /// </summary>
    /// <param name="waitMillis">When waiting, the time until the earliest in-flight slice is due for a resend, or
    /// <see cref="Timeout.Infinite"/> to wait for an acknowledgement.</param>
    /// <returns>Whether to send the slice at <see cref="_currentSliceId"/>, wait, or stop because the chunk is
    /// done.</returns>
    private SliceStep GetNextSliceStep(out int waitMillis) {
        lock (_stateLock) {
            waitMillis = Timeout.Infinite;

            // The chunk was released by a stop or reset, so wait for the cancellation that comes with it
            if (_acked == null || _sliceLengths == null || _sliceInFlight == null) {
                return SliceStep.Wait;
            }

            if (_numAckedSlices == _numSlices) {
                return SliceStep.Done;
            }

            for (var offset = 1; offset <= _numSlices; offset++) {
                var sliceId = (_currentSliceId + offset) % _numSlices;
                if (_acked[sliceId]) {
                    continue;
                }

                // A new slice may only be sent while it fits in the in-flight window
                if (!_sliceInFlight[sliceId]) {
                    if (!HasWindowCapacity(_sliceLengths[sliceId])) continue;

                    _currentSliceId = sliceId;
                    return SliceStep.Send;
                }

                // An in-flight slice is resent once it went unacknowledged for long enough
                var remainingMillis = GetMillisUntilResend(sliceId);
                if (remainingMillis <= 0) {
                    _currentSliceId = sliceId;
                    return SliceStep.Send;
                }

                waitMillis = waitMillis == Timeout.Infinite
                    ? remainingMillis
                    : System.Math.Min(waitMillis, remainingMillis);
            }

            return SliceStep.Wait;
        }
    }

    /// <summary>
    /// Get the time until the given in-flight slice is due for a resend. Must be called while holding
    /// <see cref="_stateLock"/>.
    /// </summary>
    /// <param name="sliceId">The ID of the in-flight slice.</param>
    /// <returns>The remaining milliseconds, zero or less if the slice is due now.</returns>
    private int GetMillisUntilResend(int sliceId) {
        var lastSent = _sliceLastSentTicks?[sliceId] ?? 0;
        if (lastSent == 0) return 0;

        var elapsedMillis = (Stopwatch.GetTimestamp() - lastSent) * 1000 / Stopwatch.Frequency;
        return WaitMillisResendSlice - (int) elapsedMillis;
    }

    /// <summary>
    /// Return the rented ack, pacing, in-flight and slice length arrays to the shared pool.
    /// </summary>
    private void ReleaseArrays() {
        ReturnToPool(ref _acked);
        ReturnToPool(ref _sliceLastSentTicks);
        ReturnToPool(ref _sliceInFlight);
        ReturnToPool(ref _sliceLengths);

        _numInFlightSlices = 0;
        _numInFlightBytes = 0;
    }

    /// <summary>
    /// Return the given rented array to the shared pool, if any, and clear the reference to it.
    /// </summary>
    /// <param name="array">The rented array.</param>
    /// <typeparam name="T">The element type of the array.</typeparam>
    private static void ReturnToPool<T>(ref T[]? array) {
        if (array == null) return;

        ArrayPool<T>.Shared.Return(array);
        array = null;
    }

    /// <summary>
    /// Checks whether the sender can emit a new slice without exceeding the in-flight window.
    /// </summary>
    private bool HasWindowCapacity(int sliceLength) {
        return _numInFlightSlices < MaxInFlightSlices &&
               _numInFlightBytes + sliceLength <= MaxInFlightBytes;
    }

    #endregion
}

/// <summary>
/// A slice of a chunk, copied out of the chunk and ready to be sent.
/// </summary>
/// <param name="ChunkId">The ID of the chunk the slice belongs to.</param>
/// <param name="SliceId">The ID of the slice within the chunk.</param>
/// <param name="NumSlices">The number of slices in the chunk.</param>
/// <param name="Data">The raw bytes of the slice.</param>
internal readonly record struct OutgoingSlice(byte ChunkId, ushort SliceId, ushort NumSlices, byte[] Data);

/// <summary>
/// What the send loop of <see cref="ChunkSender"/> should do next for the chunk it is sending.
/// </summary>
internal enum SliceStep {
    /// <summary>The next due slice was selected and should be sent.</summary>
    Send,

    /// <summary>No slice is due yet, so wait for an acknowledgement or the next resend.</summary>
    Wait,

    /// <summary>Every slice of the chunk is acknowledged.</summary>
    Done
}
