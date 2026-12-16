using System;
using System.Collections.Generic;

namespace SSMP.Networking.Update;

/// <summary>
/// Tracks the sequence numbers received from the remote peer, to acknowledge them in outgoing packets and to detect
/// duplicate resend data. Only used for transports that require application-level sequencing.
/// </summary>
/// <remarks>
/// Not thread-safe: the update manager calls it while holding its packet lock.
/// </remarks>
internal sealed class SequenceTracker {
    /// <summary>
    /// Threshold for sequence number wrap-around detection.
    /// </summary>
    private const ushort SequenceWrapThreshold = 32768;

    /// <summary>
    /// The latest received sequence number.
    /// </summary>
    public ushort RemoteSequence { get; private set; }

    /// <summary>
    /// The sequence numbers received within the ACK window, used to drop resend data that already arrived.
    /// </summary>
    public List<ushort> ReceivedSequences { get; } = [];

    /// <summary>
    /// Adds a received sequence number and removes the ones that fell outside the ACK window, so the list cannot grow
    /// without bound.
    /// </summary>
    /// <param name="sequence">The received sequence number.</param>
    public void AddReceived(ushort sequence) {
        ReceivedSequences.Add(sequence);

        // Keep sequences within (remoteSequence - AckSize) to remoteSequence
        if (ReceivedSequences.Count <= ConnectionManager.AckSize) return;

        var threshold = (ushort) (RemoteSequence - ConnectionManager.AckSize);
        var kept = 0;
        for (var i = 0; i < ReceivedSequences.Count; i++) {
            var seq = ReceivedSequences[i];
            if (IsSequenceGreaterThan(seq, threshold) || seq == RemoteSequence) {
                ReceivedSequences[kept++] = seq;
            }
        }

        ReceivedSequences.RemoveRange(kept, ReceivedSequences.Count - kept);
    }

    /// <summary>
    /// Makes the given sequence number the latest one, if it is newer than the current latest one.
    /// </summary>
    /// <param name="sequence">The received sequence number.</param>
    public void UpdateRemoteSequence(ushort sequence) {
        if (IsSequenceGreaterThan(sequence, RemoteSequence)) {
            RemoteSequence = sequence;
        }
    }

    /// <summary>
    /// Populates the ACK field with acknowledgment bits for recently received packets.
    /// Bit i indicates whether the packet with sequence number (remote sequence - i - 1) was received.
    /// </summary>
    /// <param name="ackField">The ACK field to populate.</param>
    public void FillAckField(bool[] ackField) {
        Array.Clear(ackField, 0, ackField.Length);

        // One pass over the (at most ~AckSize) received sequences instead of a lookup per bit
        for (var i = 0; i < ReceivedSequences.Count; i++) {
            var bit = (ushort) (RemoteSequence - ReceivedSequences[i] - 1);
            if (bit < ackField.Length) {
                ackField[bit] = true;
            }
        }
    }

    /// <summary>
    /// Forgets all received sequence numbers.
    /// </summary>
    public void Reset() {
        ReceivedSequences.Clear();
        RemoteSequence = 0;
    }

    /// <summary>
    /// Check whether the first given sequence number is greater than the second given sequence number.
    /// Accounts for sequence number wrap-around, by inverse comparison if differences are larger than half
    /// of the sequence number space.
    /// </summary>
    /// <param name="sequence1">The first sequence number to compare.</param>
    /// <param name="sequence2">The second sequence number to compare.</param>
    /// <returns>True if the first sequence number is greater than the second sequence number.</returns>
    private static bool IsSequenceGreaterThan(ushort sequence1, ushort sequence2) {
        return (sequence1 > sequence2 && sequence1 - sequence2 <= SequenceWrapThreshold) ||
               (sequence1 < sequence2 && sequence2 - sequence1 > SequenceWrapThreshold);
    }
}
