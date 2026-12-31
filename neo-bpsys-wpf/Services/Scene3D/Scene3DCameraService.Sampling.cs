using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

public partial class Scene3DCameraService
{
    private static double KeyframeSequenceDuration(CameraShot shot) =>
        shot.Keyframes.Take(Math.Max(0, shot.Keyframes.Count - 1))
            .Sum(frame => Math.Max(0.05, frame.DurationMs / 1000.0));

    /// <summary>按关键帧序列插值：逐段用起始帧的时长与缓动，播完停在最后一帧。</summary>
    private static CameraState ComputeKeyframeState(CameraShot shot, double seconds)
    {
        var frames = shot.Keyframes;
        if (frames.Count == 0)
        {
            return new CameraState
            {
                Position = shot.Position,
                LookDirection = NormalizeVector(shot.LookDirection),
                UpDirection = NormalizeVector(shot.UpDirection),
                FieldOfView = shot.FieldOfView
            };
        }

        if (frames.Count == 1) return FromKeyframe(frames[0]);

        var elapsed = 0.0;
        for (var i = 0; i < frames.Count - 1; i++)
        {
            var segment = Math.Max(0.05, frames[i].DurationMs / 1000.0);
            if (seconds <= elapsed + segment)
            {
                var local = Math.Clamp((seconds - elapsed) / segment, 0, 1);
                return InterpolateKeyframes(frames[i], frames[i + 1], EasingFactory.Apply(frames[i].Easing, local), shot.KeyframeSphericalRotation);
            }

            elapsed += segment;
        }

        return FromKeyframe(frames[^1]);
    }

    private static CameraState FromKeyframe(CameraShotKeyframe frame) => new()
    {
        Position = frame.Position,
        LookDirection = NormalizeVector(frame.LookDirection),
        UpDirection = NormalizeVector(frame.UpDirection),
        FieldOfView = frame.FieldOfView
    };

    private static CameraState InterpolateKeyframes(CameraShotKeyframe from, CameraShotKeyframe to, double t, bool sphericalRotation)
    {
        var look = NormalizeVector(new Vector3D(
            from.LookDirection.X + (to.LookDirection.X - from.LookDirection.X) * t,
            from.LookDirection.Y + (to.LookDirection.Y - from.LookDirection.Y) * t,
            from.LookDirection.Z + (to.LookDirection.Z - from.LookDirection.Z) * t));
        var up = NormalizeVector(new Vector3D(
            from.UpDirection.X + (to.UpDirection.X - from.UpDirection.X) * t,
            from.UpDirection.Y + (to.UpDirection.Y - from.UpDirection.Y) * t,
            from.UpDirection.Z + (to.UpDirection.Z - from.UpDirection.Z) * t));

        if (sphericalRotation)
        {
            var rotation = Quaternion.Slerp(CameraRotation(from.LookDirection, from.UpDirection),
                CameraRotation(to.LookDirection, to.UpDirection), t);
            var matrix = Matrix3D.Identity;
            matrix.Rotate(rotation);
            look = matrix.Transform(new Vector3D(0, 0, -1));
            up = matrix.Transform(new Vector3D(0, 1, 0));
        }

        return new CameraState
        {
            Position = new Point3D(
                from.Position.X + (to.Position.X - from.Position.X) * t,
                from.Position.Y + (to.Position.Y - from.Position.Y) * t,
                from.Position.Z + (to.Position.Z - from.Position.Z) * t),
            LookDirection = look,
            UpDirection = up,
            FieldOfView = from.FieldOfView + (to.FieldOfView - from.FieldOfView) * t
        };
    }

    private static Quaternion CameraRotation(Vector3D direction, Vector3D up)
    {
        var look = NormalizeVector(direction);
        var right = Vector3D.CrossProduct(look, up);
        if (right.LengthSquared < 1e-8)
        {
            var fallback = Math.Abs(look.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
            right = Vector3D.CrossProduct(look, fallback);
        }
        right.Normalize();
        var correctedUp = Vector3D.CrossProduct(right, look);
        correctedUp.Normalize();
        var matrix = new System.Numerics.Matrix4x4((float)right.X, (float)right.Y, (float)right.Z, 0,
            (float)correctedUp.X, (float)correctedUp.Y, (float)correctedUp.Z, 0,
            (float)-look.X, (float)-look.Y, (float)-look.Z, 0, 0, 0, 0, 1);
        var rotation = System.Numerics.Quaternion.CreateFromRotationMatrix(matrix);
        return new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W);
    }

    internal static bool ShotLoops(CameraShot shot) => shot.UseKeyframes ? shot.KeyframeLoop
        : GetEffects(shot).Any(effect => effect.Motion != CameraShotMotion.None && effect.DurationMs > 0 && effect.Loop);
    internal static CameraTimeline ShotTimeline(CameraShot shot)
    {
        var timeline = new CameraTimeline { Loop = ShotLoops(shot) };
        if (shot.UseKeyframes)
        {
            var time = 0;
            for (var index = 0; index < shot.Keyframes.Count; index++)
            {
                var frame = shot.Keyframes[index];
                timeline.AddKeyframe(new CameraKeyframe { TimeMs = time, Position = frame.Position, LookDirection = frame.LookDirection,
                    UpDirection = frame.UpDirection, FieldOfView = frame.FieldOfView, Easing = frame.Easing });
                if (index < shot.Keyframes.Count - 1) time = checked(time + Math.Max(50, frame.DurationMs));
            }
        }
        else
        {
            var duration = GetEffects(shot).Where(effect => effect.Motion != CameraShotMotion.None && effect.DurationMs > 0)
                .Select(effect => Math.Max(200, effect.DurationMs)).DefaultIfEmpty(0).Max();
            var start = new CameraKeyframe { Position = shot.Position, LookDirection = shot.LookDirection, UpDirection = shot.UpDirection, FieldOfView = shot.FieldOfView };
            timeline.AddKeyframe(start);
            if (duration > 0) { var end = start.Clone(); end.TimeMs = duration; timeline.AddKeyframe(end); }
        }
        return timeline;
    }

    internal CameraState SampleShot(CameraShot shot, double milliseconds, Point3D? target = null) => ComputeShotState(shot, milliseconds / 1000, target);

    /// <summary>按镜头起始机位依次叠加全部运镜效果，得到当前帧的相机状态。</summary>
    private CameraState ComputeShotState(CameraShot shot, double seconds, Point3D? targetOverride = null)
    {
        // 关键帧动画与运镜效果互斥：启用关键帧后只播放关键帧序列。
        if (shot.UseKeyframes)
        {
            var duration = KeyframeSequenceDuration(shot);
            return AimAtTarget(ComputeKeyframeState(shot, shot.KeyframeLoop && duration > 0 ? seconds % duration : seconds), shot, targetOverride ?? ResolveShotTarget(shot));
        }

        var state = new CameraState
        {
            Position = shot.Position,
            LookDirection = NormalizeVector(shot.LookDirection),
            UpDirection = NormalizeVector(shot.UpDirection),
            FieldOfView = shot.FieldOfView
        };

        var target = targetOverride ?? ResolveShotTarget(shot);
        if (shot.TrackTarget) state = AimAtTarget(state, shot, target);
        foreach (var effect in GetEffects(shot))
        {
            if (effect.Motion == CameraShotMotion.None || effect.DurationMs <= 0) continue;

            var duration = Math.Max(0.2, effect.DurationMs / 1000.0);
            var raw = seconds / duration;
            var progress = effect.Loop ? raw % 1.0 : Math.Min(raw, 1.0);
            var eased = EasingFactory.Apply(effect.Easing, progress);
            // 循环时用正弦做往返，单次播放时用缓动后的进度。
            var motionProgress = effect.Loop ? Math.Sin(progress * Math.PI * 2) : eased;
            ApplyEffect(ref state, effect, progress, eased, motionProgress, target);
        }

        return AimAtTarget(state, shot, target);
    }

    private void OnShotTargetsChanged(object? sender, EventArgs e)
    {
        CameraState? next = null;
        lock (_gate)
            if (_mode == CameraControlMode.Shot && _activeShot is { TrackTarget: true, Target: not null } shot && _shotTimer?.IsEnabled != true)
                next = CurrentState = ComputeShotState(shot, _shotClock.Elapsed.TotalSeconds);
        if (next.HasValue) BroadcastState(next.Value);
    }

    private Point3D? ResolveShotTarget(CameraShot shot)
    {
        if (shot.Target == null) return null;
        if (shot.Target == CameraShotTarget.Point) return shot.TargetPoint;
        var slots = _characters.Slots.Where(slot => shot.Target == CameraShotTarget.Lineup ||
            shot.Target == CameraShotTarget.Survivors && slot.Slot != Scene3DCharacterSlot.Hunter ||
            (int)shot.Target.Value == (int)slot.Slot).ToArray();
        return slots.Length == 0 ? null : new Point3D(slots.Average(slot => slot.OffsetX),
            slots.Average(slot => slot.OffsetY + slot.Scale), slots.Average(slot => slot.OffsetZ));
    }
    private static CameraState AimAtTarget(CameraState state, CameraShot shot, Point3D? target)
    {
        if (!shot.TrackTarget || target == null) return state;
        var look = target.Value - state.Position;
        if (look.LengthSquared < 1e-8) return state;
        look.Normalize(); var right = Vector3D.CrossProduct(look, new Vector3D(0, 1, 0));
        if (right.LengthSquared < 1e-8) right = new Vector3D(1, 0, 0);
        right.Normalize(); state.LookDirection = look; state.UpDirection = Vector3D.CrossProduct(right, look);
        return state;
    }

    private static void ApplyEffect(ref CameraState state, CameraShotEffect effect,
        double progress, double eased, double motionProgress, Point3D? orbitCenter = null)
    {
        switch (effect.Motion)
        {
            case CameraShotMotion.Dolly:
                state.Position += state.LookDirection * (effect.Amplitude * motionProgress);
                break;

            case CameraShotMotion.Truck:
            {
                // 使用水平视线计算右方向，俯仰不会使横移产生高度变化。
                var right = Vector3D.CrossProduct(state.LookDirection, new Vector3D(0, 1, 0));
                if (right.LengthSquared < 1e-8)
                    right = Vector3D.CrossProduct(state.LookDirection, state.UpDirection);
                if (right.LengthSquared < 1e-8) right = new Vector3D(1, 0, 0);
                right.Normalize();
                state.Position += right * (effect.Amplitude * motionProgress);
                break;
            }

            case CameraShotMotion.Pedestal:
                state.Position += new Vector3D(0, effect.Amplitude * motionProgress, 0);
                break;

            case CameraShotMotion.Orbit:
            {
                const double radius = 3.0;
                var target = orbitCenter ?? state.Position + state.LookDirection * radius;
                var angle = effect.Amplitude * Math.PI / 180.0 * motionProgress;
                var offset = state.Position - target;
                var cos = Math.Cos(angle);
                var sin = Math.Sin(angle);
                state.Position = target + new Vector3D(
                    offset.X * cos - offset.Z * sin,
                    offset.Y,
                    offset.X * sin + offset.Z * cos);
                state.LookDirection = NormalizeVector(new Vector3D(
                    state.LookDirection.X * cos - state.LookDirection.Z * sin,
                    state.LookDirection.Y,
                    state.LookDirection.X * sin + state.LookDirection.Z * cos));
                break;
            }

            case CameraShotMotion.Zoom:
            {
                var factor = effect.Loop
                    ? 1 - 0.4 * effect.Amplitude * (0.5 - 0.5 * Math.Cos(progress * Math.PI * 2))
                    : 1 - 0.4 * effect.Amplitude * eased;
                state.FieldOfView = Math.Clamp(state.FieldOfView * factor, 5, 150);
                break;
            }

            case CameraShotMotion.Pan:
            {
                // 机位固定，只把朝向绕世界 Y 轴旋转：由正对目标逐渐转到斜侧。
                var angle = effect.Amplitude * Math.PI / 180.0 * motionProgress;
                var cos = Math.Cos(angle);
                var sin = Math.Sin(angle);
                state.LookDirection = NormalizeVector(new Vector3D(
                    state.LookDirection.X * cos + state.LookDirection.Z * sin,
                    state.LookDirection.Y,
                    -state.LookDirection.X * sin + state.LookDirection.Z * cos));
                state.UpDirection = NormalizeVector(new Vector3D(
                    state.UpDirection.X * cos + state.UpDirection.Z * sin,
                    state.UpDirection.Y,
                    -state.UpDirection.X * sin + state.UpDirection.Z * cos));
                break;
            }
        }
    }

    private static CameraState ToState(CameraShot shot) => new()
    {
        Position = shot.Position,
        LookDirection = NormalizeVector(shot.LookDirection),
        UpDirection = NormalizeVector(shot.UpDirection),
        FieldOfView = shot.FieldOfView
    };

    private static Vector3D NormalizeVector(Vector3D v)
    {
        if (v.LengthSquared < 1e-8) return new Vector3D(0, 0, 1);
        v.Normalize();
        return v;
    }

}
