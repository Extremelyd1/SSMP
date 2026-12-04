using UnityEngine;

namespace SSMP.Fsm;

/// <summary>
/// Handles smooth client-side interpolation of networked entities using 
/// explicit extrapolation with RTT-adaptive error correction.
/// </summary>
/// <remarks>
/// Uses dead reckoning: the velocity is measured over recent snapshots by their local arrival times, the position
/// is advanced every frame, and a critically damped visual offset hides corrections. When snapshots stop arriving,
/// the prediction fades out and the entity settles on the last authoritative position. All positions are local.
/// Call <see cref="ManualUpdate"/> once per frame with unscaled delta time, since arrival times are unscaled.
/// </remarks>
internal class PredictiveInterpolation : MonoBehaviour {
    #region Settings

    /// <summary>Squared error above which a snapshot snaps instead of being corrected visually (4 units).</summary>
    private const float SnapThresholdSq = 16f;

    /// <summary>Squared speed below which the entity counts as standing still.</summary>
    private const float MinPredictionSpeedSq = 0.001f;

    /// <summary>Maximum measured speed in units per second.</summary>
    private const float MaxProjectedSpeed = 50f;

    /// <summary>Weight of a newly measured velocity against the current estimate.</summary>
    private const float VelocityBlendFactor = 0.7f;

    /// <summary>
    /// Preferred age in seconds of the snapshot a velocity is measured against, to average out jitter.
    /// </summary>
    private const float VelocityWindow = 0.05f;

    /// <summary>Minimum seconds between two snapshots to measure a velocity.</summary>
    private const float MinVelocitySpan = 0.02f;

    /// <summary>Snapshot gap in seconds after which the history is dropped, as the entity was idle.</summary>
    private const float MaxSampleGap = 0.25f;

    /// <summary>Expected seconds between snapshots until one has been measured.</summary>
    private const float DefaultSnapshotInterval = 1f / 60f;

    /// <summary>Bounds in seconds of the smoothed snapshot interval.</summary>
    private const float MinSnapshotInterval = 0.008f, MaxSnapshotInterval = 0.1f;

    /// <summary>Arrival gaps in seconds below this are bursts and do not update the expected interval.</summary>
    private const float MinIntervalSample = 0.004f;

    /// <summary>Weight of a new arrival gap in the expected interval.</summary>
    private const float IntervalSmoothing = 0.2f;

    /// <summary>
    /// How late the next snapshot may be before prediction fades: this many expected intervals plus
    /// <see cref="GraceJitter"/> seconds.
    /// </summary>
    private const float GraceIntervals = 1.5f, GraceJitter = 0.01f;

    /// <summary>Seconds over which prediction fades out once the grace period has passed.</summary>
    private const float FadeTime = 0.08f;

    /// <summary>Number of recent snapshots kept for measuring velocity.</summary>
    private const int HistorySize = 8;

    /// <summary>
    /// Squared distance between two snapshots below which the entity counts as stopped. Senders repeat their position
    /// once after they stop moving, so this stops the prediction as soon as that snapshot arrives.
    /// </summary>
    private const float StopDistanceSq = 0.00000001f;

    /// <summary>Squared size below which the visual correction is finished.</summary>
    private const float CorrectionEpsilonSq = 0.00000001f;

    #endregion

    #region RTT Tier Definitions

    // RTT thresholds (in milliseconds)
    private static readonly float[] RttThresholds = [20f, 50f, 100f, 180f];

    // Visual correction time per tier: LAN, Excellent, Good, Fair, Poor
    // Higher values = smoother but more latent visual corrections
    private static readonly float[] CorrectionTimes = [0.05f, 0.06f, 0.10f, 0.14f, 0.20f];

    // Prediction time cap per tier (in seconds)
    // Higher values = more extrapolation allowed before clamping
    private static readonly float[] PredictionCaps = [0.09f, 0.10f, 0.125f, 0.15f, 0.175f];

    /// <summary>Rate per second at which the smoothed RTT moves to its target.</summary>
    private const float RttSmoothingSpeed = 3f;

    /// <summary>RTT in milliseconds assumed until one is measured.</summary>
    private const float DefaultRttMs = 50f;

    #endregion

    #region Shared RTT State

    // The RTT and the values derived from it are shared by every instance, since all entities see the same network

    /// <summary>The latest measured RTT in milliseconds.</summary>
    private static float _targetRtt = DefaultRttMs;

    /// <summary>The RTT in milliseconds, smoothed toward <see cref="_targetRtt"/>.</summary>
    private static float _smoothedRtt = DefaultRttMs;

    /// <summary>The visual correction time for the smoothed RTT.</summary>
    private static float _correctionTime = InterpolateValueForRtt(DefaultRttMs, CorrectionTimes);

    /// <summary>The maximum extrapolation time for the smoothed RTT.</summary>
    private static float _predictionCap = InterpolateValueForRtt(DefaultRttMs, PredictionCaps);

    /// <summary>The frame in which the shared RTT state was last advanced.</summary>
    private static int _lastRttFrame = -1;

    #endregion

    #region State Variables

    /// <summary>The latest authoritative position.</summary>
    private Vector3 _lastServerPosition;

    /// <summary>The predicted position, without the visual offset.</summary>
    private Vector3 _logicalPosition;

    /// <summary>The estimated velocity in units per second.</summary>
    private Vector3 _velocity;

    /// <summary>Seconds since the latest snapshot.</summary>
    private float _timeSinceLastPacket;

    /// <summary>
    /// Seconds of this snapshot interval already extrapolated, so a fading velocity never moves back.
    /// </summary>
    private float _extrapolatedTime;

    /// <summary>Unscaled arrival time of the latest snapshot.</summary>
    private float _lastPacketArrivalTime;

    /// <summary>Smoothed seconds between snapshots.</summary>
    private float _expectedInterval;

    /// <summary>Offset on top of the logical position that keeps the rendered position continuous.</summary>
    private Vector3 _visualOffset;

    /// <summary>Spring velocity of <see cref="_visualOffset"/>.</summary>
    private Vector3 _visualOffsetVelocity;

    /// <summary>Ring buffer of the arrival times of recent snapshots.</summary>
    private readonly float[] _sampleTimes = new float[HistorySize];

    /// <summary>
    /// Ring buffer of the positions of recent snapshots, matching <see cref="_sampleTimes"/> by index.
    /// </summary>
    private readonly Vector3[] _samplePositions = new Vector3[HistorySize];

    /// <summary>Index in the ring buffers where the next snapshot is written.</summary>
    private int _sampleHead;

    /// <summary>Number of snapshots in the ring buffers.</summary>
    private int _sampleCount;

    /// <summary>Whether the first snapshot has been accepted.</summary>
    private bool _isInitialized;

    /// <summary>Whether there is authoritative state to update from.</summary>
    private bool _hasNewServerData;

    /// <summary>Whether snapshots stopped and the prediction was folded back onto the last position.</summary>
    private bool _isSettled;

    /// <summary>Whether the entity is settled and fully corrected, so frames can be skipped.</summary>
    private bool _isAtRest;

    #endregion

    /// <summary>The transform of this object, cached on first access.</summary>
    private Transform CachedTransform => field ??= transform;

    /// <summary>
    /// Clears the state before this component is returned to an object pool.
    /// </summary>
    private void OnDisable() {
        // Container recycled to pool: discard the old entity's state, so the first snapshot after re-enabling
        // snaps into place instead of correcting from stale data
        _isInitialized = false;
        _hasNewServerData = false;
    }

    /// <summary>
    /// Starts clean from the position the spawn system assigned.
    /// </summary>
    private void OnEnable() {
        // Fresh spawn from pool: seed all state from the position that was set on the transform before activating
        ForceSnap(CachedTransform.localPosition, Time.unscaledTime);

        // Assume a 60 Hz server until the first arrival gaps have been measured
        _expectedInterval = DefaultSnapshotInterval;

        // Wait for the first authoritative snapshot before predicting anything
        OnDisable();
    }

    /// <summary>
    /// Manually update interpolation. Call this from a centralized update loop.
    /// </summary>
    /// <param name="dt">The unscaled delta time for this frame, so prediction keeps running during hit-stop.</param>
    public void ManualUpdate(float dt) {
        // Skip until the first snapshot arrives, while at rest, and on an invalid frame time
        if (!_hasNewServerData || _isAtRest || !(dt > 0f && IsFinite(dt))) return;

        // 1. RTT Adaptation - move the shared values toward the latest measured RTT
        AdvanceRttAdaptation(dt);

        // 2. Handle Packet Loss - once the next snapshot is too late, stop predicting and settle on the last
        // authoritative position
        _timeSinceLastPacket += dt;
        if (!_isSettled && _timeSinceLastPacket > SilenceGrace() + FadeTime) {
            // Fold the extrapolated lead into the visual offset, so the rendered position stays continuous
            _visualOffset += _logicalPosition - _lastServerPosition;
            _logicalPosition = _lastServerPosition;
            _velocity = Vector3.zero;
            _isSettled = true;
        }

        // 3. Explicit Extrapolation (Dead Reckoning)
        AdvanceLogicalPrediction(dt);

        // 4. Smooth Visual Offsets
        UpdateVisualCorrection(dt);

        // 5. Apply Final State - the predicted position plus what is left of the correction
        CachedTransform.localPosition = _logicalPosition + _visualOffset;

        // Once settled and fully corrected nothing changes until the next snapshot, so later frames can be skipped
        _isAtRest = _isSettled && _visualOffset.sqrMagnitude == 0f && _visualOffsetVelocity.sqrMagnitude == 0f;
    }

    /// <summary>
    /// Apply a new authoritative position.
    /// </summary>
    /// <param name="newPos">The local position.</param>
    public void SetNewPosition(Vector3 newPos) {
        // Never let an invalid position into the prediction
        if (!IsFinite(newPos)) return;

        var now = Time.unscaledTime;
        var arrivalGap = now - _lastPacketArrivalTime;
        _hasNewServerData = true;

        // 1. Snap Check - the first position, and a jump too large to correct visually, are applied at once
        if (!_isInitialized || (newPos - _logicalPosition).sqrMagnitude > SnapThresholdSq) {
            _isInitialized = true;
            ForceSnap(newPos, now);
            return;
        }

        // 2. Snapshot Timing
        _lastPacketArrivalTime = now;

        if (arrivalGap > MaxSampleGap) {
            // The entity was idle, so the older snapshots no longer describe its motion
            _sampleCount = 0;
            _velocity = Vector3.zero;
        } else if (arrivalGap >= MinIntervalSample) {
            // Bursts of snapshots that arrive together would shrink the expected interval, so only real gaps count
            var interval = Mathf.Clamp(arrivalGap, MinSnapshotInterval, MaxSnapshotInterval);
            _expectedInterval = Mathf.Lerp(_expectedInterval, interval, IntervalSmoothing);
        }

        // 3. Visual Offset Calculation (Continuity Logic)
        // Keep the rendered position while the logical position jumps to the new authoritative one:
        // RenderedPos = LogicalPos + Offset, so NewOffset = OldRenderedPos - NewLogicalPos
        _visualOffset = CachedTransform.localPosition - newPos;
        _logicalPosition = newPos;

        // 4. Velocity Estimation
        PushSample(now, newPos);
        if ((newPos - _lastServerPosition).sqrMagnitude <= StopDistanceSq) {
            // Entity has stopped - zero the velocity at once instead of predicting past where it stopped
            _velocity = Vector3.zero;
        } else {
            UpdateVelocityEstimate(now, newPos);
        }

        // 5. Commit State - restart the extrapolation from the new snapshot
        _lastServerPosition = newPos;
        _timeSinceLastPacket = 0f;
        _extrapolatedTime = 0f;
        _isSettled = false;
        _isAtRest = false;
    }

    /// <summary>
    /// Adapts interpolation parameters based on measured RTT.
    /// Call this whenever you measure/update the client's RTT. The RTT is shared by every instance and smoothed in
    /// <see cref="ManualUpdate"/>, so adaptation does not depend on how often this is called.
    /// </summary>
    /// <param name="rttMs">Round-trip time in milliseconds</param>
    public static void AdaptToRTT(float rttMs) {
        if (IsFinite(rttMs)) _targetRtt = Mathf.Max(0f, rttMs);
    }

    /// <summary>Seconds the next snapshot may be late before prediction starts fading out.</summary>
    private float SilenceGrace() => GraceIntervals * _expectedInterval + GraceJitter;

    /// <summary>
    /// Advance the logical position up to the prediction time cap, fading the velocity once the next snapshot is
    /// later than expected.
    /// </summary>
    /// <param name="dt">Unscaled frame time in seconds.</param>
    private void AdvanceLogicalPrediction(float dt) {
        // Nothing to extrapolate when standing still
        if (_velocity.sqrMagnitude <= 0f) return;

        // Fade the velocity out linearly once the next snapshot is later than expected
        var lateness = _timeSinceLastPacket - SilenceGrace();
        var fade = lateness <= 0f ? 1f : 1f - lateness / FadeTime;
        if (fade <= 0f) return;

        // Only extrapolate up to the prediction cap per snapshot, so a lag spike cannot fling the entity away
        var predictionDeltaTime = Mathf.Min(dt, Mathf.Max(0f, _predictionCap - _extrapolatedTime));
        if (predictionDeltaTime <= 0f) return;

        _logicalPosition += _velocity * (fade * predictionDeltaTime);
        _extrapolatedTime += predictionDeltaTime;
    }

    /// <summary>
    /// Damp the visual offset critically toward zero, with the Padé approximation of common smooth-damp code.
    /// </summary>
    /// <param name="dt">Unscaled frame time in seconds.</param>
    private void UpdateVisualCorrection(float dt) {
        // Clear an offset too small to see, so the entity can come to rest
        if (_visualOffset.sqrMagnitude <= CorrectionEpsilonSq &&
            _visualOffsetVelocity.sqrMagnitude <= CorrectionEpsilonSq) {
            _visualOffset = Vector3.zero;
            _visualOffsetVelocity = Vector3.zero;
            return;
        }

        // Padé approximation of exp(-x), which is cheaper than Mathf.Exp
        var omega = 2f / Mathf.Max(0.0001f, _correctionTime);
        var x = omega * dt;
        var exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        var temp = (_visualOffsetVelocity + omega * _visualOffset) * dt;

        _visualOffsetVelocity = (_visualOffsetVelocity - omega * temp) * exp;
        _visualOffset = (_visualOffset + temp) * exp;
    }

    /// <summary>
    /// Add a snapshot to the ring buffers, overwriting the oldest one when they are full.
    /// </summary>
    /// <param name="time">The arrival time of the snapshot.</param>
    /// <param name="position">The position of the snapshot.</param>
    private void PushSample(float time, Vector3 position) {
        _sampleTimes[_sampleHead] = time;
        _samplePositions[_sampleHead] = position;
        _sampleHead = (_sampleHead + 1) % HistorySize;
        if (_sampleCount < HistorySize) _sampleCount++;
    }

    /// <summary>
    /// Update the velocity from the newest snapshot and the newest older one that is at least
    /// <see cref="VelocityWindow"/> old, or else the oldest one.
    /// </summary>
    /// <param name="now">The arrival time of the newest snapshot.</param>
    /// <param name="newPos">The position of the newest snapshot.</param>
    private void UpdateVelocityEstimate(float now, Vector3 newPos) {
        if (_sampleCount < 2) return;

        // Walk back from the newest older snapshot until one is old enough to average out jitter
        var reference = 0;
        for (var i = 1; i < _sampleCount; i++) {
            reference = (_sampleHead - 1 - i + 2 * HistorySize) % HistorySize;
            if (now - _sampleTimes[reference] >= VelocityWindow) break;
        }

        // Snapshots too close together give an unreliable velocity
        var span = now - _sampleTimes[reference];
        if (span < MinVelocitySpan) return;

        var instantVelocity = (newPos - _samplePositions[reference]) / span;
        if (!IsFinite(instantVelocity)) return;

        // Entity has stopped - zero the velocity at once to prevent gliding
        var instantSpeedSq = instantVelocity.sqrMagnitude;
        if (instantSpeedSq < MinPredictionSpeedSq) {
            _velocity = Vector3.zero;
            return;
        }

        // Clamp the velocity to prevent the entity being flung on lag spikes
        if (instantSpeedSq > MaxProjectedSpeed * MaxProjectedSpeed) {
            instantVelocity = instantVelocity.normalized * MaxProjectedSpeed;
        }

        // Blend toward the new velocity for smooth prediction
        _velocity = Vector3.Lerp(_velocity, instantVelocity, VelocityBlendFactor);
    }

    /// <summary>
    /// Forces the position to the given position.
    /// </summary>
    /// <param name="position">Vector3 containing the position to snap to.</param>
    /// <param name="arrivalTime">The arrival time of the snapshot with this position.</param>
    private void ForceSnap(Vector3 position, float arrivalTime) {
        // Reset the position and everything that moves it
        _lastServerPosition = position;
        _logicalPosition = position;

        _velocity = Vector3.zero;
        _visualOffset = Vector3.zero;
        _visualOffsetVelocity = Vector3.zero;

        // Restart the timing from this snapshot
        _timeSinceLastPacket = 0f;
        _extrapolatedTime = 0f;
        _lastPacketArrivalTime = arrivalTime;

        // Restart the velocity history from this snapshot only
        _sampleHead = 0;
        _sampleCount = 0;
        PushSample(arrivalTime, position);

        _isSettled = false;
        _isAtRest = false;

        CachedTransform.localPosition = position;
    }

    /// <summary>
    /// Smooth the shared RTT independent of frame rate and derive the adaptive values, at most once per frame.
    /// </summary>
    /// <param name="dt">Unscaled frame time in seconds.</param>
    private static void AdvanceRttAdaptation(float dt) {
        // Every instance calls this each frame, but the shared state only needs to advance once
        if (_lastRttFrame == Time.frameCount) return;
        _lastRttFrame = Time.frameCount;

        // Exponential smoothing that converges at the same speed at any frame rate
        _smoothedRtt = Mathf.Lerp(_smoothedRtt, _targetRtt, 1f - Mathf.Exp(-RttSmoothingSpeed * dt));
        _correctionTime = InterpolateValueForRtt(_smoothedRtt, CorrectionTimes);
        _predictionCap = InterpolateValueForRtt(_smoothedRtt, PredictionCaps);
    }

    /// <summary>
    /// Interpolates a value from the tier arrays based on RTT.
    /// </summary>
    private static float InterpolateValueForRtt(float rtt, float[] tierValues) {
        // Below minimum threshold - use LAN tier
        if (rtt <= RttThresholds[0]) {
            return tierValues[0];
        }

        // Find which tier range we're in and interpolate
        for (var i = 0; i < RttThresholds.Length; i++) {
            if (rtt <= RttThresholds[i]) {
                var prevThreshold = (i == 0) ? 0f : RttThresholds[i - 1];
                var t = Mathf.InverseLerp(prevThreshold, RttThresholds[i], rtt);
                return Mathf.Lerp(tierValues[i], tierValues[i + 1], t);
            }
        }

        // Above maximum threshold - use Poor tier
        return tierValues[^1];
    }

    /// <summary>Whether every component of the given vector is a finite number.</summary>
    private static bool IsFinite(Vector3 value) => IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);

    /// <summary>Whether the given value is a finite number.</summary>
    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
