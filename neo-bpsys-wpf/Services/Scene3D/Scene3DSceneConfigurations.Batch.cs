using System.IO;
using System.Text;
using System.Text.Json;

namespace neo_bpsys_wpf.Services.Scene3D;

public sealed partial class Scene3DSceneConfigurations
{
    internal PendingBatch WriteDraftBatch(IReadOnlyDictionary<string, string> values)
    {
        var pending = new PendingBatch(this);
        try
        {
            foreach (var (file, json) in values)
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid scene configuration object.");
                if (_validators.TryGetValue(file, out var validate)) validate(json);
                var path = PathFor(file);
                if (_invalidReads.Contains(path)) throw new IOException(_errors[path]);
                pending.Add(file, path, File.Exists(path) ? File.ReadAllBytes(path) : null, Encoding.UTF8.GetBytes(json));
            }
            pending.Write(); return pending;
        }
        catch { pending.Dispose(); throw; }
    }

    internal sealed class PendingBatch(Scene3DSceneConfigurations owner) : IDisposable
    {
        private readonly List<(string File, string Path, byte[]? Before, byte[] After)> _files = [];
        private int _written;
        private bool _committed;
        internal void Add(string file, string path, byte[]? before, byte[] after) => _files.Add((file, path, before, after));
        internal void Write()
        {
            foreach (var file in _files)
            {
                try { owner.Write(file.File, Encoding.UTF8.GetString(file.After)); }
                finally
                {
                    if (System.IO.File.Exists(file.Path) && System.IO.File.ReadAllBytes(file.Path).AsSpan().SequenceEqual(file.After)) _written++;
                }
            }
        }
        internal void Commit() => _committed = true;
        /// <summary>未提交时恢复本批次实际写过的原始内容；不覆盖并发发生的文件修改。</summary>
        /// <exception cref="IOException">回滚失败或发现并发写入。</exception>
        public void Dispose()
        {
            if (_committed) return;
            var errors = new List<Exception>();
            for (var index = _written - 1; index >= 0; index--)
            {
                var file = _files[index];
                try
                {
                    if (!System.IO.File.Exists(file.Path) || !System.IO.File.ReadAllBytes(file.Path).AsSpan().SequenceEqual(file.After))
                        throw new IOException("Scene configuration changed during draft commit.");
                    if (file.Before == null) System.IO.File.Delete(file.Path);
                    else
                    {
                        var temporary = file.Path + "." + Guid.NewGuid().ToString("N") + ".rollback";
                        try { System.IO.File.WriteAllBytes(temporary, file.Before); System.IO.File.Move(temporary, file.Path, true); }
                        finally { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    owner.ReadFailed(file.File, ex); errors.Add(ex);
                }
            }
            _written = 0; _committed = true;
            if (errors.Count > 0) throw new IOException(string.Join(Environment.NewLine, errors.Select(error => error.Message)), new AggregateException(errors));
        }
    }
}
