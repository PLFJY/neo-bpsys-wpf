using System.IO;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Helpers;

namespace neo_bpsys_wpf.Services.Scene3D;

public partial class Scene3DCameraService
{
    internal static void ValidateShotNumbers(CameraShot shot)
    {
        static bool Point(Point3D value) => double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);
        static bool Vector(Vector3D value) => double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);
        if (!Point(shot.Position) || !Vector(shot.LookDirection) || !Vector(shot.UpDirection) || !Point(shot.TargetPoint) ||
            !double.IsFinite(shot.FieldOfView) || !double.IsFinite(shot.Amplitude) || shot.Effects == null || shot.Keyframes == null ||
            shot.Effects.Any(effect => effect == null || !double.IsFinite(effect.Amplitude)) ||
            shot.Keyframes.Any(frame => frame == null || !Point(frame.Position) || !Vector(frame.LookDirection) ||
                !Vector(frame.UpDirection) || !double.IsFinite(frame.FieldOfView)))
            throw new InvalidDataException(I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DShotNumbersInvalid"));
    }
    internal static bool IsShotDataValid(CameraShot shot)
    {
        try { ValidateShotNumbers(shot); return true; }
        catch (InvalidDataException) { return false; }
    }
}
