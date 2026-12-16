using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using SSMP.Networking.Packet.Update;
using SSMP.Networking.Update;

namespace SSMP.Networking;

/// <summary>
/// Manages packet reliability by detecting lost packets and triggering resends.
/// Uses RttTracker for RTT-based loss detection.
/// </summary>
internal class ReliabilityManager<TOutgoing, TPacketId>(
    UpdateManager<TOutgoing, TPacketId> updateManager,
    RttTracker rttTracker
)
    where TOutgoing : UpdatePacket<TPacketId>, new()
    where TPacketId : Enum {
    private readonly ConcurrentDictionary<ushort, TrackedPacket> _sentPackets = new();

    /// <summary>
    /// Records that a packet was sent for reliability tracking.
    /// </summary>
    public void OnSendPacket(ushort sequence, TOutgoing packet) {
        CheckForLostPackets();
        _sentPackets[sequence] = new TrackedPacket { Packet = packet };
    }

    /// <summary>
    /// Records that an ACK was received, removing the packet from tracking.
    /// </summary>
    public void OnAckReceived(ushort sequence) {
        _sentPackets.TryRemove(sequence, out _);
    }

    /// <summary>
    /// Checks all sent packets for those exceeding maximum expected RTT.
    /// Removes them from tracking as lost and resends reliable data if needed. A late ACK for a removed packet is a
    /// harmless no-op.
    /// </summary>
    private void CheckForLostPackets() {
        var maxExpectedRtt = rttTracker.MaximumExpectedRtt;
        var currentTimestamp = Stopwatch.GetTimestamp();

        foreach (var (key, tracked) in _sentPackets) {
            var elapsedTicks = currentTimestamp - tracked.Timestamp;
            var elapsedMs = elapsedTicks * 1000 / Stopwatch.Frequency;

            if (elapsedMs <= maxExpectedRtt) {
                continue;
            }

            // If a concurrent ACK already removed the entry, the packet arrived and nothing needs resending
            if (!_sentPackets.TryRemove(key, out _)) {
                continue;
            }

            // Still tracked for RTT: if the ACK arrives late after all, it is the sample that raises the RTT and
            // with it the loss timeout. Without it, a ping above the minimum timeout freezes the RTT estimate
            if (tracked.Packet.ContainsReliableData) {
                updateManager.ResendReliableData(tracked.Packet);
            }
        }
    }

    /// <summary>
    /// Tracks a sent packet with its send timestamp.
    /// </summary>
    private class TrackedPacket {
        public TOutgoing Packet { get; init; } = null!;
        public long Timestamp { get; } = Stopwatch.GetTimestamp();
    }
}
