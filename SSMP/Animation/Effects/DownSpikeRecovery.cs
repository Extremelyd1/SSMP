using SSMP.Internals;
using SSMP.Networking.Packet;
using UnityEngine;
using Logger = SSMP.Logging.Logger;

namespace SSMP.Animation.Effects;

/// <summary>
/// Abstract base class for the animation effect of down spike recovery. This only checks whether a Seafarer crests
/// is used and will then play the down slash animation. This is necessary because for these crests, only the recovery
/// is played, not the down spike itself.
/// </summary>
internal class DownSpikeRecovery : DownSpike {
    /// <inheritdoc/>
    public override void Play(GameObject playerObject, CrestType crestType, byte[]? effectInfo) {
        if (effectInfo == null || effectInfo.Length < 1) {
            Logger.Error("Could not get null or empty effect info for DownSpikeRecovery");
            return;
        }

        var packet = new Packet(effectInfo);
        var slashEffects = packet.ReadBitFlag<SlashEffect>();

        var toolCrest = ToolItemManager.GetCrestByName(crestType.ToInternal());
        if (toolCrest == null) {
            Logger.Error($"Could not find unknown ToolCrest with type: {crestType}, {crestType.ToInternal()}");
            return;
        }

        if (!crestType.IsSeafarer()) {
            return;
        }

        Play(playerObject, SlashType.Down, crestType, slashEffects);
    }
}
