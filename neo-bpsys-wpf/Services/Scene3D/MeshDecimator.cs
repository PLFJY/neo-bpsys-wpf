using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 运行时网格简化器。
/// 采用「位置网格 + 连通分量聚簇」：把顶点按位置落入均匀网格，同一格内只有被同一条
/// 三角形边连接的顶点才会合并（并查集）。这样平滑曲面可正常降面，而 UV / 法线接缝
/// 两侧的顶点因不共享三角形边而被天然保留，维持贴图与硬边的主要外观。
/// </summary>
public static class MeshDecimator
{
    /// <summary>整场景简化的目标三角面预算（约 20 万面，对应流畅 60fps 的经验值）。</summary>
    public const int DefaultTargetTriangleBudget = 200_000;

    /// <summary>单个部件保留的最小三角面数；低于此值不再简化，避免小道具被抹平。</summary>
    private const int MinTrianglesPerPart = 64;

    /// <summary>单个部件至少保留原三角面的比例下限，防止过度简化。</summary>
    private const double MinKeepRatio = 0.02;

    /// <summary>网格搜索的分辨率上限（每轴网格数）。</summary>
    private const int MaxResolution = 2048;

    /// <summary>
    /// 按全局三角面预算简化场景中的所有部件。
    /// 每个部件按其三角面占比分摊预算；已低于预算或占比过小的部件保持不变。
    /// </summary>
    /// <param name="parts">原始场景部件。</param>
    /// <param name="targetBudget">整场景目标三角面总数。</param>
    /// <returns>简化后的部件列表（材质与变换保持不变，仅替换几何）。</returns>
    public static IReadOnlyList<Scene3DPart> SimplifyScene(IReadOnlyList<Scene3DPart> parts, int targetBudget)
    {
        if (parts is not { Count: > 0 }) return [];
        if (targetBudget <= 0) return parts;

        long totalTriangles = 0;
        foreach (var part in parts)
            totalTriangles += part.Geometry.TriangleIndices.Count / 3;

        if (totalTriangles <= targetBudget) return parts;

        var ratio = (double)targetBudget / totalTriangles;
        var result = new List<Scene3DPart>(parts.Count);
        foreach (var part in parts)
        {
            var mesh = part.Geometry;
            var triangles = mesh.TriangleIndices.Count / 3;
            if (triangles == 0)
            {
                result.Add(part);
                continue;
            }

            var target = (int)Math.Round(triangles * ratio);
            target = Math.Max(target, Math.Min(MinTrianglesPerPart, triangles));
            target = Math.Max(target, (int)Math.Ceiling(triangles * MinKeepRatio));
            if (target >= triangles)
            {
                result.Add(part);
                continue;
            }

            var simplified = Simplify(mesh, target);
            result.Add(part with { Geometry = simplified });
        }

        return result;
    }

    /// <summary>
    /// 将单个网格简化到不超过指定三角面数（近似）。
    /// 通过二分搜索网格分辨率，使聚类后的三角面数尽量贴近但不超过目标值。
    /// </summary>
    /// <param name="mesh">原始网格。</param>
    /// <param name="targetTriangleCount">目标三角面数（不含本数以上）。</param>
    /// <returns>简化后的新网格；几何已冻结。若无需简化则返回原网格。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="mesh"/> 为 null。</exception>
    public static MeshGeometry3D Simplify(MeshGeometry3D mesh, int targetTriangleCount)
    {
        if (mesh == null) throw new ArgumentNullException(nameof(mesh));

        var positions = mesh.Positions;
        var indices = mesh.TriangleIndices;
        var triangleCount = indices.Count / 3;

        if (positions.Count == 0 || triangleCount == 0 ||
            targetTriangleCount <= 0 || targetTriangleCount >= triangleCount)
        {
            return mesh;
        }

        ComputeBounds(positions, out var minX, out var minY, out var minZ, out var extent);
        if (extent <= 0) return mesh;

        // 最粗分辨率（2x2x2）也无法降到目标以下时，直接取最粗结果。
        var bestResolution = 2;
        var bestCount = ClusterTriangleCount(positions, indices, minX, minY, minZ, extent, bestResolution);

        if (bestCount > targetTriangleCount)
        {
            return BuildMesh(mesh, positions, indices, minX, minY, minZ, extent, bestResolution);
        }

        // 二分搜索最大的分辨率，使得聚类后三角面数 <= 目标（分辨率越大保留越多细节）。
        var lo = 3;
        var hi = MaxResolution;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var count = ClusterTriangleCount(positions, indices, minX, minY, minZ, extent, mid);
            if (count <= targetTriangleCount)
            {
                bestResolution = mid;
                bestCount = count;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        // 最佳分辨率已接近上限，说明几乎无需合并，直接返回原网格以避免质量损失。
        if (bestResolution >= MaxResolution - 1 && bestCount >= triangleCount * 0.98)
            return mesh;

        return BuildMesh(mesh, positions, indices, minX, minY, minZ, extent, bestResolution);
    }

    private static void ComputeBounds(Point3DCollection positions,
        out double minX, out double minY, out double minZ, out double extent)
    {
        minX = minY = minZ = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;
        var maxZ = double.MinValue;

        for (var i = 0; i < positions.Count; i++)
        {
            var p = positions[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Z < minZ) minZ = p.Z;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
            if (p.Z > maxZ) maxZ = p.Z;
        }

        extent = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
    }

    /// <summary>
    /// 计算指定网格分辨率下，聚簇并剔除退化三角形后的三角面数。
    /// 不做重复面去重，结果略大于最终值，用于二分搜索的安全上界估计。
    /// </summary>
    private static int ClusterTriangleCount(
        Point3DCollection positions, Int32Collection indices,
        double minX, double minY, double minZ, double extent, int resolution)
    {
        var clusterOf = BuildClusters(positions, indices, minX, minY, minZ, extent, resolution, out _);

        var count = 0;
        for (var i = 0; i + 2 < indices.Count; i += 3)
        {
            var a = indices[i];
            var b = indices[i + 1];
            var c = indices[i + 2];
            if ((uint)a >= clusterOf.Length || (uint)b >= clusterOf.Length || (uint)c >= clusterOf.Length)
                continue;
            var ca = clusterOf[a];
            var cb = clusterOf[b];
            var cc = clusterOf[c];
            if (ca == cb || cb == cc || ca == cc) continue;
            count++;
        }

        return count;
    }

    /// <summary>
    /// 用并查集把同一位置格内、被三角形边连通的顶点合并为一个簇。
    /// 返回「旧顶点索引 -> 新簇索引」的映射；接缝两侧顶点因不共享三角形边而分属不同簇。
    /// </summary>
    private static int[] BuildClusters(
        Point3DCollection positions, Int32Collection indices,
        double minX, double minY, double minZ, double extent, int resolution,
        out int newClusterCount)
    {
        var n = positions.Count;
        var invCell = resolution / extent;

        var cell = new CellKey[n];
        for (var i = 0; i < n; i++)
        {
            var p = positions[i];
            cell[i] = new CellKey(
                (int)Math.Floor((p.X - minX) * invCell),
                (int)Math.Floor((p.Y - minY) * invCell),
                (int)Math.Floor((p.Z - minZ) * invCell));
        }

        var parent = new int[n];
        var rank = new int[n];
        for (var i = 0; i < n; i++) parent[i] = i;

        for (var i = 0; i + 2 < indices.Count; i += 3)
        {
            var a = indices[i];
            var b = indices[i + 1];
            var c = indices[i + 2];
            if ((uint)a >= n || (uint)b >= n || (uint)c >= n) continue;

            if (cell[a].Equals(cell[b])) Union(parent, rank, a, b);
            if (cell[b].Equals(cell[c])) Union(parent, rank, b, c);
            if (cell[a].Equals(cell[c])) Union(parent, rank, a, c);
        }

        var clusterOf = new int[n];
        var rootToCluster = new Dictionary<int, int>();
        var next = 0;
        for (var i = 0; i < n; i++)
        {
            var root = Find(parent, i);
            if (!rootToCluster.TryGetValue(root, out var id))
            {
                id = next++;
                rootToCluster[root] = id;
            }
            clusterOf[i] = id;
        }

        newClusterCount = next;
        return clusterOf;
    }

    private static int Find(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static void Union(int[] parent, int[] rank, int a, int b)
    {
        a = Find(parent, a);
        b = Find(parent, b);
        if (a == b) return;
        if (rank[a] < rank[b]) parent[a] = b;
        else if (rank[a] > rank[b]) parent[b] = a;
        else { parent[b] = a; rank[a]++; }
    }

    /// <summary>按选定分辨率重建网格：合并顶点取均值、剔除退化与重复三角形。</summary>
    private static MeshGeometry3D BuildMesh(
        MeshGeometry3D source, Point3DCollection positions, Int32Collection indices,
        double minX, double minY, double minZ, double extent, int resolution)
    {
        var clusterOf = BuildClusters(positions, indices, minX, minY, minZ, extent, resolution, out var newCount);
        var n = positions.Count;

        var hasNormals = source.Normals != null && source.Normals.Count == n;
        var hasUvs = source.TextureCoordinates != null && source.TextureCoordinates.Count == n;

        var sx = new double[newCount];
        var sy = new double[newCount];
        var sz = new double[newCount];
        var su = new double[newCount];
        var sv = new double[newCount];
        var snx = new double[newCount];
        var sny = new double[newCount];
        var snz = new double[newCount];
        var cnt = new int[newCount];

        var sourceNormals = source.Normals;
        var sourceUvs = source.TextureCoordinates;

        for (var i = 0; i < n; i++)
        {
            var id = clusterOf[i];
            var p = positions[i];
            sx[id] += p.X;
            sy[id] += p.Y;
            sz[id] += p.Z;
            cnt[id]++;

            if (hasUvs)
            {
                var tc = sourceUvs![i];
                su[id] += tc.X;
                sv[id] += tc.Y;
            }

            if (hasNormals)
            {
                var nm = sourceNormals![i];
                snx[id] += nm.X;
                sny[id] += nm.Y;
                snz[id] += nm.Z;
            }
        }

        var newPositions = new Point3DCollection(newCount);
        Vector3DCollection? newNormals = hasNormals ? new Vector3DCollection(newCount) : null;
        PointCollection? newUvs = hasUvs ? new PointCollection(newCount) : null;

        for (var i = 0; i < newCount; i++)
        {
            var c = cnt[i];
            if (c == 0)
            {
                newPositions.Add(new Point3D());
                continue;
            }

            newPositions.Add(new Point3D(sx[i] / c, sy[i] / c, sz[i] / c));

            if (hasUvs)
                newUvs!.Add(new System.Windows.Point(su[i] / c, sv[i] / c));

            if (hasNormals)
            {
                var nx = snx[i] / c;
                var ny = sny[i] / c;
                var nz = snz[i] / c;
                var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 1e-8)
                    newNormals!.Add(new Vector3D(nx / len, ny / len, nz / len));
                else
                    newNormals!.Add(new Vector3D(0, 1, 0));
            }
        }

        var newIndices = new Int32Collection();
        var seen = new HashSet<(int, int, int)>();
        for (var i = 0; i + 2 < indices.Count; i += 3)
        {
            var a = indices[i];
            var b = indices[i + 1];
            var c = indices[i + 2];
            if ((uint)a >= n || (uint)b >= n || (uint)c >= n) continue;

            var ca = clusterOf[a];
            var cb = clusterOf[b];
            var cc = clusterOf[c];
            if (ca == cb || cb == cc || ca == cc) continue;

            // 排序后去重，避免重复面翻倍。
            int min, mid, max;
            if (ca < cb) { min = ca; max = cb; } else { min = cb; max = ca; }
            if (cc < min) { mid = min; min = cc; }
            else if (cc > max) { mid = max; max = cc; }
            else { mid = cc; }

            if (seen.Add((min, mid, max)))
            {
                newIndices.Add(ca);
                newIndices.Add(cb);
                newIndices.Add(cc);
            }
        }

        var result = new MeshGeometry3D
        {
            Positions = newPositions,
            TriangleIndices = newIndices
        };
        if (newNormals != null) result.Normals = newNormals;
        if (newUvs != null) result.TextureCoordinates = newUvs;
        result.Freeze();
        return result;
    }

    /// <summary>位置网格键：三个轴的网格坐标，相同键的顶点才可能被合并。</summary>
    private readonly struct CellKey : IEquatable<CellKey>
    {
        public readonly int X, Y, Z;

        public CellKey(int x, int y, int z)
        {
            X = x; Y = y; Z = z;
        }

        public bool Equals(CellKey other) => X == other.X && Y == other.Y && Z == other.Z;

        public override bool Equals(object? obj) => obj is CellKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = 17;
                h = h * 31 + X;
                h = h * 31 + Y;
                h = h * 31 + Z;
                return h;
            }
        }
    }
}
