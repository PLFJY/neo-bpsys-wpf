using System.Windows.Media.Media3D;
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
                DirectorEvent.GuidanceStarted => 8, DirectorEvent.Idle => 6,
                DirectorEvent.PickSur or DirectorEvent.SurvivorsCompleted => 7,
                DirectorEvent.PickHun or DirectorEvent.HunterPicked => 5,
                DirectorEvent.Survivor1Picked => 1, DirectorEvent.Survivor2Picked => 2,
                DirectorEvent.Survivor3Picked => 3, DirectorEvent.Survivor4Picked => 4, _ => 0
            }),
            EndBehavior = kind == DirectorEvent.EndGuidance ? DirectorShotEnd.Hold
                : kind == DirectorEvent.Idle ? DirectorShotEnd.Loop : DirectorShotEnd.ResumeAutomatic
        }).ToList()
    };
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
            var center = new Point3D(list.Average(s => s.OffsetX), list.Average(s => s.OffsetY + s.Scale), list.Average(s => s.OffsetZ));
            var dx = list.Max(s => s.OffsetX) - list.Min(s => s.OffsetX);
            var dz = list.Max(s => s.OffsetZ) - list.Min(s => s.OffsetZ);
            var dy = list.Max(s => s.OffsetY) - list.Min(s => s.OffsetY);
            return (center, Math.Max(6, Math.Sqrt(dx * dx + dy * dy + dz * dz) * 1.4 + list.Max(s => s.Scale)));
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
            shots.Add(Make(i + 1, new Point3D(slot.OffsetX, slot.OffsetY + slot.Scale, slot.OffsetZ), Math.Max(2, 4 * slot.Scale), CameraShotMotion.Dolly, 0.4));
        }
        shots.Add(Make(6, all.Center, all.Distance, CameraShotMotion.Orbit, 35));
        var survivors = Bounds(slots.Where(s => s.Slot != Scene3DCharacterSlot.Hunter));
        shots.Add(Make(7, survivors.Center, survivors.Distance));
        shots.Add(Make(8, all.Center, all.Distance + 2, CameraShotMotion.Dolly, 2));
        return shots;
    }
}
