using System.Windows.Media.Media3D;
using System.Text.Json;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Helpers;

namespace neo_bpsys_wpf.Services.Scene3D;

internal static class Scene3DDefaultDirectorPlan
{
    internal static DirectorEvent? FromAction(GameAction action) => action switch
    {
        GameAction.BanMap => DirectorEvent.BanMap, GameAction.PickMap => DirectorEvent.PickMap,
        GameAction.PickCamp => DirectorEvent.PickCamp, GameAction.BanSur => DirectorEvent.BanSur,
        GameAction.BanHun => DirectorEvent.BanHun, GameAction.PickSur => DirectorEvent.PickSur,
        GameAction.PickHun => DirectorEvent.PickHun, GameAction.PickSurTalent => DirectorEvent.PickSurTalent,
        GameAction.PickHunTalent => DirectorEvent.PickHunTalent, GameAction.DistributeChara => DirectorEvent.DistributeChara,
        GameAction.EndGuidance => DirectorEvent.EndGuidance, _ => null
    };
    internal static DirectorPlan Create() => new()
    {
        Version = 1,
        Bindings = Enum.GetValues<DirectorEvent>().Select(kind => new DirectorEventBinding
        {
            Event = kind,
            ShotId = "director.builtin." + (kind switch
            {
                DirectorEvent.GuidanceStarted => 8, DirectorEvent.Idle => 9,
                DirectorEvent.PickSur or DirectorEvent.SurvivorsCompleted => 7,
                DirectorEvent.PickHun or DirectorEvent.HunterPicked => 5,
                DirectorEvent.Survivor1Picked => 1, DirectorEvent.Survivor2Picked => 2,
                DirectorEvent.Survivor3Picked => 3, DirectorEvent.Survivor4Picked => 4, _ => 0
            }),
            EndBehavior = kind == DirectorEvent.EndGuidance ? DirectorShotEnd.Hold
                : DirectorShotEnd.ResumeAutomatic,
            Transition = DirectorTransition.Smooth,
            TransitionMs = kind == DirectorEvent.Idle ? 1800 : 1500
        }).ToList()
    };
    internal static bool IsDefaultPlan(DirectorPlan? plan) => plan != null &&
        JsonSerializer.Serialize(plan) == JsonSerializer.Serialize(Create());

    internal static DirectorPlan CreateMigrated(IEnumerable<CameraShot> shots)
    {
        var plan = Create();
        foreach (var group in shots.Where(shot => shot.TriggerAction != GameAction.None).GroupBy(shot => shot.TriggerAction))
            if (FromAction(group.Key) is { } kind) plan.Bindings.Single(binding => binding.Event == kind).ShotId = group.First().Id;
        return plan;
    }
    internal static IReadOnlyList<CameraShot> CreateShots(IReadOnlyList<Scene3DCharacterSlotState> slots)
    {
        static (Point3D Center, double Distance) Bounds(IEnumerable<Scene3DCharacterSlotState> values)
        {
            var list = values.ToArray();
            var center = new Point3D(list.Average(s => s.OffsetX), list.Average(s => s.OffsetY + 0.85 * s.Scale * s.ModelScaleMultiplier), list.Average(s => s.OffsetZ));
            var dx = list.Max(s => s.OffsetX) - list.Min(s => s.OffsetX);
            var dz = list.Max(s => s.OffsetZ) - list.Min(s => s.OffsetZ);
            var dy = list.Max(s => s.OffsetY) - list.Min(s => s.OffsetY);
            return (center, Math.Max(6, Math.Sqrt(dx * dx + dy * dy + dz * dz) * 1.4 + list.Max(s => s.Scale * s.ModelScaleMultiplier)));
        }
        CameraShot Make(int id, Point3D center, double distance, CameraShotMotion motion = CameraShotMotion.None, double amplitude = 0)
        {
            var position = new Point3D(center.X, center.Y + distance * 0.15, center.Z - distance);
            var look = center - position; look.Normalize();
            return new CameraShot { Id = $"director.builtin.{id}", Name = I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, $"Scene3DDirectorShot{id}"),
                Position = position, LookDirection = look, UpDirection = new(0, 1, 0), FieldOfView = 50,
                Target = id is >= 1 and <= 5 ? (CameraShotTarget)(id - 1) : id == 7 ? CameraShotTarget.Survivors : CameraShotTarget.Lineup,
                TrackTarget = true, Motion = motion, Amplitude = amplitude, DurationMs = id == 6 ? 15000 : 4000, Loop = id == 6 };
        }
        var all = Bounds(slots);
        var shots = new List<CameraShot> { Make(0, all.Center, all.Distance) };
        for (var i = 0; i < 5; i++)
        {
            var slot = slots.Single(s => (int)s.Slot == i);
            var characterScale = slot.Scale * slot.ModelScaleMultiplier;
            shots.Add(Make(i + 1, new Point3D(slot.OffsetX, slot.OffsetY + 0.85 * characterScale, slot.OffsetZ), Math.Max(2.6, 4.4 * characterScale), CameraShotMotion.Dolly, 0.35));
        }
        shots.Add(Make(6, all.Center, all.Distance, CameraShotMotion.Orbit, 35));
        var survivors = Bounds(slots.Where(s => s.Slot != Scene3DCharacterSlot.Hunter));
        shots.Add(Make(7, survivors.Center, survivors.Distance));
        shots.Add(Make(8, all.Center, all.Distance + 2, CameraShotMotion.Dolly, 2));
        CameraShot Path(int id, CameraShotTarget target, params (Point3D Position, int Duration)[] keys)
        {
            var shot = Make(id, all.Center, all.Distance, CameraShotMotion.None);
            shot.Name = I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, $"Scene3DDirectorShot{id}");
            shot.Target = target; shot.TrackTarget = true; shot.UseKeyframes = true; shot.KeyframeLoop = false;
            shot.Keyframes = keys.Select((key, index) =>
            {
                var look = all.Center - key.Position; look.Normalize();
                return new CameraShotKeyframe { Position = key.Position, LookDirection = look, UpDirection = new(0, 1, 0),
                    FieldOfView = 50, DurationMs = key.Duration, Easing = EasingType.CubicInOut, Index = index };
            }).ToList();
            return shot;
        }
        for (var i = 0; i < 5; i++)
        {
            var shot = shots.Single(value => value.Id == $"director.builtin.{i + 1}");
            var slot = slots.Single(value => (int)value.Slot == i);
            var characterScale = slot.Scale * slot.ModelScaleMultiplier;
            var focus = new Point3D(slot.OffsetX, slot.OffsetY + 0.85 * characterScale, slot.OffsetZ);
            var distance = Math.Max(2.6, 4.4 * characterScale);
            var arc = distance * Math.Sin(Math.PI / 9);
            shot.DurationMs = 6500; shot.UseKeyframes = true; shot.KeyframeLoop = false;
            shot.Keyframes = new[] { -1d, 0d, 1d }.Select((side, index) =>
            {
                var position = new Point3D(focus.X + arc * side, focus.Y + 0.18 * (index == 1 ? 1 : 0), focus.Z - Math.Sqrt(distance * distance - arc * arc));
                var look = focus - position; look.Normalize();
                return new CameraShotKeyframe { Position = position, LookDirection = look, UpDirection = new(0, 1, 0),
                    FieldOfView = characterScale > 1.8 ? 47 : 50, DurationMs = index == 1 ? 3000 : 1750,
                    Easing = EasingType.CubicInOut, Index = index };
            }).ToList();
        }
        var c = all.Center; var d = all.Distance;
        shots.Add(Path(9, CameraShotTarget.Lineup,
            (new Point3D(c.X - 1.8, c.Y + 3.1, c.Z - d), 7500),
            (new Point3D(c.X, c.Y + 3.35, c.Z - d - 0.5), 7500),
            (new Point3D(c.X + 1.8, c.Y + 3.1, c.Z - d), 7500)));
        shots.Add(Path(10, CameraShotTarget.Lineup,
            (new Point3D(c.X, c.Y + 4.2, c.Z - d - 5), 8500),
            (new Point3D(c.X - 0.4, c.Y + 3.2, c.Z - d - 1.2), 8500)));
        shots.Add(Path(11, CameraShotTarget.Lineup,
            (new Point3D(c.X - 4.2, c.Y + 3.2, c.Z - d + 1.5), 7000),
            (new Point3D(c.X - 2.2, c.Y + 3.45, c.Z - d - 0.5), 7000),
            (new Point3D(c.X, c.Y + 3.1, c.Z - d), 4000)));
        shots.Add(Path(12, CameraShotTarget.Lineup,
            (new Point3D(c.X - 0.8, c.Y + 2.7, c.Z - d - 0.5), 6000),
            (new Point3D(c.X, c.Y + 3.5, c.Z - d), 5000),
            (new Point3D(c.X + 0.8, c.Y + 2.9, c.Z - d - 0.3), 5000)));
        shots.Add(Path(13, CameraShotTarget.Lineup,
            (new Point3D(c.X - 2.5, c.Y + 3.1, c.Z - d + 0.2), 5500),
            (new Point3D(c.X - 1.2, c.Y + 3.35, c.Z - d - 0.7), 5000),
            (new Point3D(c.X + 1.2, c.Y + 3.35, c.Z - d - 0.7), 5000),
            (new Point3D(c.X + 2.5, c.Y + 3.1, c.Z - d + 0.2), 5500)));
        return shots;
    }
}
