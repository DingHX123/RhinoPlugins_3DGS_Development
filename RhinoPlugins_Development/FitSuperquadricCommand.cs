using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;

namespace RhinoPlugins_Development
{
    /// <summary>
    /// FitSuperquadric（验证模块·椭球采样阶段）：
    /// 对当前显示的全部高斯椭球（ImportGaussianSplat 加载的 splat 数据）进行
    /// 六顶点表面采样——每个椭球在其三个主轴方向取 6 个顶点 p_i± = c ± R(a_i·e_i)，
    /// 采样点权重与"采样点到椭球中点的距离"成正比（轴顶点的距离恰为半轴长 a_i），
    /// 且每椭球的权重和归一化为有效体积 opacity·(4/3)π·a1·a2·a3（与 sqmesh 采样约定一致）。
    /// 所有的采样点以带权着色的点云形式加入当前文档（图层 SQFit/samples，
    /// 点色从蓝到红映射权重高低）。
    /// </summary>
    public class FitSuperquadricCommand : Command
    {
        public override string EnglishName => "FitSuperquadric";

        private const string LayerSamples = "SQFit/samples";

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (doc == null)
                return Result.Failure;

            // ==================== 数据源：显示中的高斯椭球 ====================
            Splat[] splats = GetActiveSplats();
            if (splats == null || splats.Length == 0)
            {
                RhinoApp.WriteLine("当前没有已加载的高斯 splat 数据，请先运行 ImportGaussianSplat。");
                return Result.Failure;
            }

            // ==================== 选项 ====================
            OptionDouble sigmaFactor = new OptionDouble(2.0, 0.5, 5.0);
            OptionInteger maxSplats = new OptionInteger(0, 0, 100000000);
            // maxSplats = 0 表示不限制；>0 时按等步长抽取不超过该数量的椭球

            GetOption go = new GetOption();
            go.SetCommandPrompt("Ellipsoid sampling options (Enter to continue)");
            go.AcceptNothing(true);
            go.AddOptionDouble("SigmaFactor", ref sigmaFactor);
            go.AddOptionInteger("MaxSplats", ref maxSplats);
            GetResult gr;
            do
            {
                gr = go.Get();
            }
            while (gr == GetResult.Option);
            if (go.CommandResult() != Result.Success)
                return Result.Cancel;

            double factor = sigmaFactor.CurrentValue;
            int cap = maxSplats.CurrentValue;

            // 等步长抽取（cap=0 表示全量）
            Splat[] source = splats;
            if (cap > 0 && splats.Length > cap)
            {
                int step = (int)Math.Ceiling(splats.Length / (double)cap);
                List<Splat> picked = new List<Splat>(splats.Length / step + 1);
                for (int i = 0; i < splats.Length; i += step)
                    picked.Add(splats[i]);
                source = picked.ToArray();
                RhinoApp.WriteLine(string.Format(
                    "椭球数量超过上限，按步长 {0} 抽取：{1:N0} -> {2:N0}",
                    step, splats.Length, source.Length));
            }

            // ==================== 六顶点加权采样 ====================
            Stopwatch sw = Stopwatch.StartNew();
            List<Point3d> points;
            List<double> weights;
            EllipsoidSampler.SampleAll(source, factor, out points, out weights);
            sw.Stop();
            if (points.Count == 0)
            {
                RhinoApp.WriteLine("采样结果为空。");
                return Result.Failure;
            }

            // ==================== 创建采样点（按权重着色）====================
            PointCloud cloud = new PointCloud();
            double maxW = 0.0;
            for (int i = 0; i < weights.Count; i++)
            {
                if (weights[i] > maxW) maxW = weights[i];
            }
            if (maxW <= 0.0) maxW = 1.0;
            for (int i = 0; i < points.Count; i++)
            {
                double t = weights[i] / maxW; // 0..1，蓝 -> 红
                Color c = Color.FromArgb(
                    (int)Math.Round(60 + 195 * t),
                    (int)Math.Round(90 + 30 * Math.Abs(t - 0.5) * 2.0 * 0.4),
                    (int)Math.Round(255 - 200 * t));
                cloud.Add(points[i], c);
            }

            int layerIdx = EnsureLayer(doc, LayerSamples, Color.FromArgb(120, 180, 255));
            var attributes = new ObjectAttributes();
            attributes.LayerIndex = layerIdx;
            attributes.Name = "SuperquadricFit_samples";

            Guid id = doc.Objects.AddPointCloud(cloud, attributes);
            if (id == Guid.Empty)
            {
                RhinoApp.WriteLine("点云加入文档失败。");
                return Result.Failure;
            }

            doc.Views.Redraw();
            RhinoApp.WriteLine(string.Format(
                "椭球采样完成：{0:N0} 个椭球 -> {1:N0} 个采样点（每椭球 6 顶点，" +
                "权重∝到椭球中点距离，每椭球权重和=有效体积），用时 {2:F2}s。" +
                "点云已加入图层 {3}（点色蓝=小权重，红=大权重）。",
                source.Length, points.Count, sw.Elapsed.TotalSeconds, LayerSamples));
            return Result.Success;
        }

        /// <summary>取当前激活的 splat 数据（优先显示管道中的最新实例）。</summary>
        private static Splat[] GetActiveSplats()
        {
            var conduit = SplatDisplayConduit.Instance;
            if (conduit != null && conduit.Enabled && conduit.Instances != null
                && conduit.Instances.Count > 0)
            {
                SplatInstance last = conduit.Instances[conduit.Instances.Count - 1];
                if (last != null && last.Splats != null && last.Splats.Length > 0)
                    return last.Splats;
            }
            return ImportGaussianSplatCommand.LoadedSplats;
        }

        /// <summary>按 "a/b/c" 路径逐级创建图层，返回路径对应的图层索引。</summary>
        private static int EnsureLayer(RhinoDoc doc, string path, Color color)
        {
            string[] parts = path.Split('/');
            string parent = string.Empty;
            int index = -1;
            foreach (string part in parts)
            {
                string full = string.IsNullOrEmpty(parent) ? part : parent + "::" + part;
                Layer found = doc.Layers.FindName(full);
                if (found == null)
                {
                    Layer layer = new Layer();
                    layer.Name = part;
                    layer.Color = color;
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Layer parentLayer = doc.Layers.FindName(parent);
                        if (parentLayer != null)
                            layer.ParentLayerId = parentLayer.Id;
                    }
                    index = doc.Layers.Add(layer);
                }
                else
                {
                    index = found.Index;
                }
                parent = full;
            }
            return index;
        }
    }

    /// <summary>
    /// 高斯椭球六顶点加权采样器（与 sqmesh.sampling.sample_gaussian_surfaces 同一约定）：
    /// 每个椭球取三主轴正负方向 6 个顶点；点权重 ∝ 该点到椭球中点的距离（=半轴长），
    /// 每椭球权重和 = opacity·(4/3)π·a1·a2·a3。
    /// </summary>
    internal static class EllipsoidSampler
    {
        public static void SampleAll(Splat[] splats, double sigmaFactor,
            out List<Point3d> points, out List<double> weights)
        {
            points = new List<Point3d>(splats.Length * 6);
            weights = new List<double>(splats.Length * 6);

            for (int i = 0; i < splats.Length; i++)
            {
                Splat s = splats[i];

                // 半轴长 a_i = sigma_factor * scale_i（SplatLoader 已还原为线性值）
                double a1 = sigmaFactor * s.ScaleX;
                double a2 = sigmaFactor * s.ScaleY;
                double a3 = sigmaFactor * s.ScaleZ;
                if (a1 <= 0.0 || a2 <= 0.0 || a3 <= 0.0)
                    continue;
                if (!(IsFinite(a1) && IsFinite(a2) && IsFinite(a3)))
                    continue;

                // 四元数 (w,x,y,z) -> 旋转矩阵
                double qw = s.RotW, qx = s.RotX, qy = s.RotY, qz = s.RotZ;
                double norm = qw * qw + qx * qx + qy * qy + qz * qz;
                if (norm < 1e-12)
                {
                    qw = 1.0; qx = qy = qz = 0.0; norm = 1.0;
                }
                double inv = 1.0 / Math.Sqrt(norm);
                qw *= inv; qx *= inv; qy *= inv; qz *= inv;

                double m00 = 1 - 2 * (qy * qy + qz * qz);
                double m01 = 2 * (qx * qy - qw * qz);
                double m02 = 2 * (qx * qz + qw * qy);
                double m10 = 2 * (qx * qy + qw * qz);
                double m11 = 1 - 2 * (qx * qx + qz * qz);
                double m12 = 2 * (qy * qz - qw * qx);
                double m20 = 2 * (qx * qz - qw * qy);
                double m21 = 2 * (qy * qz + qw * qx);
                double m22 = 1 - 2 * (qx * qx + qy * qy);

                // 6 个轴顶点（局部系）±a_i·e_i，旋转到世界系后平移
                double[] lx = { a1, -a1, 0.0, 0.0, 0.0, 0.0 };
                double[] ly = { 0.0, 0.0, a2, -a2, 0.0, 0.0 };
                double[] lz = { 0.0, 0.0, 0.0, 0.0, a3, -a3 };
                // 每点到椭球中点的距离 = 所在半轴长
                double[] dist = { a1, a1, a2, a2, a3, a3 };

                // 有效体积（透明度按字节透明度 A/255 计入），权重和 = 有效体积
                double opacity = s.A / 255.0;
                double volume = (4.0 / 3.0) * Math.PI * a1 * a2 * a3 * opacity;
                double meanDist = (dist[0] + dist[1] + dist[2] + dist[3] + dist[4] + dist[5]) / 6.0;
                double scale = volume / (6.0 * meanDist);

                for (int k = 0; k < 6; k++)
                {
                    double x = m00 * lx[k] + m01 * ly[k] + m02 * lz[k];
                    double y = m10 * lx[k] + m11 * ly[k] + m12 * lz[k];
                    double z = m20 * lx[k] + m21 * ly[k] + m22 * lz[k];
                    points.Add(new Point3d(s.X + x, s.Y + y, s.Z + z));
                    weights.Add(dist[k] * scale);
                }
            }
        }

        private static bool IsFinite(double v)
        {
            return !(double.IsNaN(v) || double.IsInfinity(v));
        }
    }
}
