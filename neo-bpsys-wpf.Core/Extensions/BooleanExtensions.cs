namespace neo_bpsys_wpf.Core.Extensions;

/// <summary>
/// 用来快速拿 bool 对应的 int 值用的
/// </summary>
public static class BooleanExtensions
{
    extension(bool value)
    {
        /// <summary>
        /// 将 bool 转换为 int
        /// </summary>
        public int AsInt => value ? 1 : 0;
    }
}