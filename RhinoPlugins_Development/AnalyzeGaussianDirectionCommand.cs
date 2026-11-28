using Rhino.Commands;
using Rhino.Input;
using Rhino.Input.Custom;
using Rhino;
using System;
using System.Collections.Generic;
using Rhino.DocObjects;
using Rhino.Geometry;
using System.Drawing;

namespace RhinoPlugins_Development
{
    /// <summary>
    /// AnalyzeGaussianDirections：分析当前 3dgs 模型中所有高斯椭球的方向信息。
    ///
    /// 1) 在高斯模型外围生成一个包裹所有高斯椭球的包围球；
    /// 2) 对每个椭球：长轴方向与球心确定一个平面，在该平面内过椭球中心作长轴的
    ///    垂线，垂线与球面的最近交点为该椭球在球体表面的映射点；
    /// 3) 由映射点向球心作一个小圆柱体，长度 = 椭球长轴长度 × 不透明度；
    /// 4) 映射完成后统一调整球体与圆柱大小（分布调整系数），让映射分布更充分；
    /// 5) 球体与圆柱体均为透明材质，并归入同一组；
    /// 6) 可选：把圆柱端点拟合成表面起伏的封闭球面（方向-半径场）；
    ///    可选：球面展开到平面时带上映射位置与圆柱高度，并在平面模式下
    ///    把圆柱端点拟合成起伏曲面（高度 = 端点径向距离场）。
    /// </summary>
    public class AnalyzeGaussianDirectionCommand : Command
    {
        /// <summary>与渲染椭球一致的 σ 倍率（长半轴 = scale × 该值）</summary>
        private const double SigmaMultiplier = 3.0;

        public override string EnglishName => "AnalyzeGaussianDirections";

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            // ---- 选择当前显示的 3dgs 模型 ----
            SplatInstance instance = SplatDisplayConduit.GetTargetInstance(
                doc, "选择要分析方向的 3dgs 模型");
            if (instance == null || instance.Splats == null || instance.Splats.Length == 0)
            {
                RhinoApp.WriteLine("当前没有可分析的 3dgs 模型（请先 ImportGaussianSplat 导入并显示）");
                return Result.Failure;
            }

            Splat[] splats = instance.Splats;

            // ---- 清理上一次运行的分析产物（GaussDir_* 图层 / 命名），
            //      避免新旧圆柱混在视图中导致框选时无法关联关系链 ----
            var staleIds = new List<Guid>();
            foreach (var ro in doc.Objects)
            {
                string layerName = ro.Attributes.LayerIndex >= 0 &&
                    ro.Attributes.LayerIndex < doc.Layers.Count
                    ? doc.Layers[ro.Attributes.LayerIndex].Name ?? ""
                    : "";
                string objName = ro.Attributes.Name ?? "";
                if (layerName.StartsWith("GaussDir_") || objName.StartsWith("GaussDir_"))
                    staleIds.Add(ro.Id);
            }
            if (staleIds.Count > 0)
            {
                uint clearUndo = doc.BeginUndoRecord("Clear previous GaussDir analysis");
                doc.Objects.Delete(staleIds, true);
                doc.EndUndoRecord(clearUndo);
                RhinoApp.WriteLine(
                    $"已清除上一次方向分析的产物 {staleIds.Count} 个对象（重新生成）");
            }

            // ---- 图层：圆柱 / 起伏球体 / 球体 / 起伏平面 / 平面圆柱 / 展开元素 ----
            int sphereLayer = EnsureLayer(doc, "GaussDir_01_Sphere", Color.FromArgb(120, 180, 220));
            int cylLayer = EnsureLayer(doc, "GaussDir_02_Cylinders", Color.FromArgb(255, 140, 60));
            int bumpyLayer = EnsureLayer(doc, "GaussDir_03_BumpyFit", Color.FromArgb(90, 200, 120));
            int planarLayer = EnsureLayer(doc, "GaussDir_04_PlanarBumpy", Color.FromArgb(90, 200, 120));
            int planarCylLayer = EnsureLayer(doc, "GaussDir_05_PlanarCylinders", Color.FromArgb(255, 170, 90));
            int unwrapLayer = EnsureLayer(doc, "GaussDir_06_Unwrap", Color.FromArgb(150, 150, 160));

            // ---- 参数：最大映射（圆柱）数量，在全部高斯中均匀抽样 ----
            int maxMappings = 10000;
            using (var gn = new GetNumber())
            {
                gn.SetCommandPrompt("最大映射（圆柱）数量");
                gn.SetDefaultNumber(maxMappings);
                gn.SetLowerLimit(1, false);
                gn.SetUpperLimit(200000, false);
                if (gn.Get() == GetResult.Number)
                    maxMappings = Math.Max(1, (int)gn.Number());
            }

            // ---- 参数：分布调整系数（球半径 = 系数 × 最小包围半径） ----
            double spreadFactor = 1.5;
            using (var gn = new GetNumber())
            {
                gn.SetCommandPrompt("分布调整系数（球半径 = 系数 × 最小包围半径，越大分布越充分）");
                gn.SetDefaultNumber(spreadFactor);
                gn.SetLowerLimit(1.0, true);
                if (gn.Get() == GetResult.Number)
                    spreadFactor = Math.Max(1.0, gn.Number());
            }

            // ---- 参数：小圆柱半径（占球半径比例） ----
            double cylinderRadiusRatio = 0.01;
            using (var gn = new GetNumber())
            {
                gn.SetCommandPrompt("小圆柱半径（占球半径的比例）");
                gn.SetDefaultNumber(cylinderRadiusRatio);
                gn.SetLowerLimit(0.0001, true);
                if (gn.Get() == GetResult.Number)
                    cylinderRadiusRatio = Math.Max(1e-4, gn.Number());
            }

            // ---- 可选功能开关（OptionToggle，与 ImportGaussianSplat 的 AutoCrop 一致），默认开启 ----
            bool fitEndpoints = true;
            bool createUnwrap = true;
            GetOption featureOptions = new GetOption();
            featureOptions.SetCommandPrompt("Optional features");
            featureOptions.AcceptNothing(true);
            OptionToggle fitToggle = new OptionToggle(fitEndpoints, "Off", "On");
            OptionToggle unwrapToggle = new OptionToggle(createUnwrap, "Off", "On");
            featureOptions.AddOptionToggle("FitClosedSurface", ref fitToggle);
            featureOptions.AddOptionToggle("PlaneUnwrap", ref unwrapToggle);

            GetResult featureResult;
            do
            {
                featureResult = featureOptions.Get();
            }
            while (featureResult == GetResult.Option);

            // 开关的最终值由 RhinoCommon 通过 OptionToggle 回写
            fitEndpoints = fitToggle.CurrentValue;
            createUnwrap = unwrapToggle.CurrentValue;

            if (featureOptions.CommandResult() != Result.Success)
                return Result.Failure;

            // ---- 包围球：球心取所有高斯的加权中心（按不透明度加权），
            //      半径包裹每个椭球（中心距 + 3σ 最大半轴） ----
            double weightSum = 0.0, wx = 0.0, wy = 0.0, wz = 0.0;
            var bbox = new BoundingBox();
            for (int i = 0; i < splats.Length; i++)
            {
                double weight = MathUtil.Clamp(splats[i].A / 255.0, 0.0, 1.0);
                wx += weight * splats[i].X;
                wy += weight * splats[i].Y;
                wz += weight * splats[i].Z;
                weightSum += weight;
                bbox.Union(new Point3d(splats[i].X, splats[i].Y, splats[i].Z));
            }
            Point3d sphereCenter = weightSum > 1e-12
                ? new Point3d(wx / weightSum, wy / weightSum, wz / weightSum)
                : bbox.Center;

            double enclosingRadius = 0.0;
            for (int i = 0; i < splats.Length; i++)
            {
                var center = new Point3d(splats[i].X, splats[i].Y, splats[i].Z);
                double maxScale = Math.Max(splats[i].ScaleX,
                    Math.Max(splats[i].ScaleY, splats[i].ScaleZ));
                double reach = center.DistanceTo(sphereCenter)
                               + SigmaMultiplier * maxScale;
                if (reach > enclosingRadius)
                    enclosingRadius = reach;
            }
            if (enclosingRadius <= 1e-12)
            {
                RhinoApp.WriteLine("高斯模型包围球半径为 0，无法分析");
                return Result.Failure;
            }

            double sphereRadius = spreadFactor * enclosingRadius;
            double cylinderRadius = sphereRadius * cylinderRadiusRatio;

            // ---- 均匀抽样并逐个计算映射点与圆柱 ----
            int sampleStep = Math.Max(1,
                (int)Math.Ceiling((double)splats.Length / (double)maxMappings));

            uint undo = doc.BeginUndoRecord("AnalyzeGaussianDirections");
            int groupIndex = doc.Groups.Add();
            var cylinderBreps = new List<Brep>();
            var cylIds = new List<Guid>();            // 圆柱对象 Id（与 endpointPoints 同序）
            var relationIds = new List<string>();     // 椭球-球内圆柱-平面圆柱 关系链 Id
            int gridNLon = 0, gridNLat = 0;           // 起伏场网格分辨率（平面圆柱尺寸用）
            var mappingDirs = new List<Vector3d>();   // 映射点方向（相对球心的单位向量）
            var endpointPoints = new List<Point3d>(); // 圆柱末端点（朝向球心一端）
            var cylinderLengths = new List<double>(); // 圆柱长度（长轴 × 不透明度）
            int skipped = 0;

            for (int i = 0; i < splats.Length; i += sampleStep)
            {
                Splat s = splats[i];

                double axisLength, opacity;
                Vector3d longAxis = LongAxisDirection(s, out axisLength, out opacity);
                var center = new Point3d(s.X, s.Y, s.Z);

                // 长轴与球心确定平面；平面内过中心作长轴的垂线（指向球心一侧）
                Vector3d toCenter = sphereCenter - center;
                Vector3d perp;
                Vector3d planeNormal = Vector3d.CrossProduct(longAxis, toCenter);
                if (toCenter.Length < 1e-12 || planeNormal.Length < 1e-12)
                {
                    // 长轴正对球心：平面退化，任取一个与长轴垂直的方向
                    Vector3d helper = Math.Abs(longAxis.X) < 0.9
                        ? Vector3d.XAxis : Vector3d.YAxis;
                    perp = Vector3d.CrossProduct(longAxis, helper);
                }
                else
                {
                    perp = toCenter - (toCenter * longAxis) * longAxis;
                }
                if (!perp.Unitize() || perp.Length < 1e-12)
                {
                    skipped++;
                    continue;
                }

                // 垂线与球面的最近交点 = 映射点
                Vector3d d = center - sphereCenter;
                double b = 2.0 * (d * perp);
                double c0 = d * d - sphereRadius * sphereRadius;
                double disc = b * b - 4.0 * c0;
                if (disc < 0.0)
                {
                    skipped++;
                    continue;
                }
                double sqrtDisc = Math.Sqrt(disc);
                double t1 = (-b - sqrtDisc) / 2.0;
                double t2 = (-b + sqrtDisc) / 2.0;
                double tHit;
                if (t1 > 1e-9) tHit = t1;
                else if (t2 > 1e-9) tHit = t2;
                else
                {
                    skipped++;
                    continue;
                }
                Point3d mappingPoint = center + tHit * perp;

                // 由映射点指向球心的小圆柱：长度 = 长轴长度 × 不透明度
                double length = axisLength * opacity;
                if (length < 1e-9)
                {
                    skipped++;
                    continue;
                }
                Vector3d axis = sphereCenter - mappingPoint;
                if (!axis.Unitize() || axis.Length < 1e-12)
                {
                    skipped++;
                    continue;
                }
                var circle = new Circle(new Plane(mappingPoint, axis), cylinderRadius);
                var cylinder = new Cylinder(circle, length);
                Brep cylBrep = cylinder.ToBrep(true, true);
                if (cylBrep == null)
                {
                    skipped++;
                    continue;
                }
                cylinderBreps.Add(cylBrep);
                mappingDirs.Add((mappingPoint - sphereCenter) / sphereRadius);
                endpointPoints.Add(mappingPoint + axis * length);
                cylinderLengths.Add(length);
            }

            if (cylinderBreps.Count == 0)
            {
                RhinoApp.WriteLine("没有生成任何有效映射（请检查高斯数据）");
                doc.EndUndoRecord(undo);
                return Result.Failure;
            }

            // ---- 创建透明球体 ----
            var sphereBrep = new Sphere(sphereCenter, sphereRadius).ToBrep();
            var sphereAttrs = new ObjectAttributes { Name = "GaussDir_Sphere" };
            sphereAttrs.AddToGroup(groupIndex);
            sphereAttrs.LayerIndex = sphereLayer;
            Color sphereColor = Color.FromArgb(120, 180, 220);
            Guid sphereId = doc.Objects.AddBrep(sphereBrep, sphereAttrs);
            ApplyTransparentMaterial(doc, sphereId, sphereColor, 0.85);

            // ---- 创建透明圆柱体（与球同组；写入关系 Id 供亮显命令使用） ----
            Color cylColor = Color.FromArgb(255, 140, 60);
            int created = 0;
            for (int k = 0; k < cylinderBreps.Count; k++)
            {
                string relationId = Guid.NewGuid().ToString();
                int splatIndex = k * sampleStep;
                var attrs = new ObjectAttributes { Name = $"GaussDir_Cyl_{k}" };
                attrs.AddToGroup(groupIndex);
                attrs.LayerIndex = cylLayer;
                attrs.SetUserString("GaussDir_RelationId", relationId);
                attrs.SetUserString("GaussDir_SplatIndex", splatIndex.ToString());
                attrs.SetUserString("GaussDir_ProxyIndex", k.ToString());
                attrs.SetUserString("GaussDir_ProxyCloudId", instance.ProxyObjectId.ToString());
                Guid id = doc.Objects.AddBrep(cylinderBreps[k], attrs);
                if (id != Guid.Empty)
                {
                    cylIds.Add(id);
                    relationIds.Add(relationId);
                    ApplyTransparentMaterial(doc, id, cylColor, 0.5);
                    created++;
                }
            }

            // ---- 可选功能 1：圆柱端点拟合"表面起伏"的封闭球面（方向-半径场） ----
            double minR = 0.0, maxR = 0.0, meanR = 0.0;
            double[,] radiusGrid = null;
            bool fitDone = false;
            if (fitEndpoints || createUnwrap)
            {
                int nLon = 72, nLat = 36;
                // 细分到每格 ≈ 每个端点，使起伏面尽量逐点对应
                while (nLon < 288 && endpointPoints.Count > (long)nLon * nLat)
                {
                    nLon *= 2;
                    nLat *= 2;
                }
                if (BuildSphericalRadiiGrid(endpointPoints, sphereCenter, nLon, nLat,
                        out radiusGrid, out minR, out maxR, out meanR))
                {
                    SmoothRadiusGrid(radiusGrid, 1);
                    fitDone = true;
                    gridNLon = nLon;
                    gridNLat = nLat;
                    if (fitEndpoints)
                    {
                        Mesh bumpySphere = BuildBumpySphereMesh(radiusGrid, sphereCenter);
                        var fitAttrs = new ObjectAttributes { Name = "GaussDir_BumpyFitSurface" };
                        fitAttrs.AddToGroup(groupIndex);
                        fitAttrs.LayerIndex = bumpyLayer;
                        Guid fitId = doc.Objects.AddMesh(bumpySphere, fitAttrs);
                        ApplyTransparentMaterial(doc, fitId, Color.FromArgb(90, 200, 120), 0.25);

                        // 端点标记：起伏面在其方向上直接对应每个圆柱端点
                        var fitEndpointCloud = new PointCloud();
                        foreach (Point3d p in endpointPoints)
                            fitEndpointCloud.Add(p);
                        var fitEndpointAttrs = new ObjectAttributes
                        {
                            Name = "GaussDir_BumpyFitSurface_Endpoints"
                        };
                        fitEndpointAttrs.AddToGroup(groupIndex);
                        fitEndpointAttrs.LayerIndex = bumpyLayer;
                        doc.Objects.AddPointCloud(fitEndpointCloud, fitEndpointAttrs);
                        RhinoApp.WriteLine(
                            $"端点起伏球面拟合：半径范围 [{minR:F4}, {maxR:F4}]，" +
                            $"平均 {meanR:F4}（方向网格 {nLon}×{nLat}）");
                    }
                }
                else if (fitEndpoints)
                {
                    RhinoApp.WriteLine("端点起伏球面拟合失败（点分布退化），已跳过");
                }
            }

            // ---- 可选功能 2：球面平面展开（带映射位置与圆柱高度）+ 平面起伏曲面 ----
            if (createUnwrap)
            {
                Point3d baseA = new Point3d(bbox.Max.X + sphereRadius, bbox.Min.Y, bbox.Min.Z);
                double widthA = 2.0 * Math.PI * sphereRadius;
                double heightA = Math.PI * sphereRadius;
                var planeA = CreateUnwrapPlane(baseA, sphereRadius);
                var attrsA = new ObjectAttributes { Name = "GaussDir_SphereUnwrap" };
                attrsA.AddToGroup(groupIndex);
                attrsA.LayerIndex = unwrapLayer;
                Guid unwrapId = doc.Objects.AddSurface(planeA, attrsA);
                ApplyTransparentMaterial(doc, unwrapId, Color.FromArgb(120, 180, 220), 0.6);

                // 分析球映射点方向展开为平面上的点云
                var cloudA = new PointCloud();
                foreach (Vector3d dir in mappingDirs)
                {
                    Point2d uv = UnwrapUV(dir);
                    cloudA.Add(new Point3d(baseA.X + uv.X * widthA,
                        baseA.Y + uv.Y * heightA, baseA.Z));
                }
                var cloudAttrsA = new ObjectAttributes { Name = "GaussDir_SphereUnwrap_Points" };
                cloudAttrsA.AddToGroup(groupIndex);
                cloudAttrsA.LayerIndex = unwrapLayer;
                doc.Objects.AddPointCloud(cloudA, cloudAttrsA);

                // 圆柱高度一起映射：在每个映射位置按圆柱长度画竖直高度线
                double maxLen = 0.0;
                foreach (double len in cylinderLengths)
                    maxLen = Math.Max(maxLen, len);
                double barScale = maxLen > 1e-12 ? (0.15 * widthA) / maxLen : 1.0;
                var barAttrs = new ObjectAttributes
                {
                    Name = "GaussDir_SphereUnwrap_HeightBars",
                    ObjectColor = Color.FromArgb(255, 140, 60),
                    ColorSource = ObjectColorSource.ColorFromObject
                };
                barAttrs.AddToGroup(groupIndex);
                barAttrs.LayerIndex = unwrapLayer;
                int bars = 0;
                for (int k = 0; k < mappingDirs.Count; k++)
                {
                    Point2d uv = UnwrapUV(mappingDirs[k]);
                    double bx = baseA.X + uv.X * widthA;
                    double by = baseA.Y + uv.Y * heightA;
                    Guid lineId = doc.Objects.AddLine(
                        new Point3d(bx, by, baseA.Z),
                        new Point3d(bx, by, baseA.Z + cylinderLengths[k] * barScale),
                        barAttrs);
                    if (lineId != Guid.Empty)
                        bars++;
                }
                RhinoApp.WriteLine(
                    $"球面平面展开已创建：{widthA:F3} × {heightA:F3}，映射点 {cloudA.Count}，" +
                    $"高度线 {bars} 根（高度放大 {barScale:F1} 倍）");

                // 平面映射模式下把圆柱端点拟合成起伏曲面（高度 = 端点径向距离场）
                if (fitDone)
                {
                    Point3d baseB = new Point3d(baseA.X + widthA + 0.5 * sphereRadius,
                        baseA.Y, baseA.Z);
                    Mesh planarBumpy = BuildPlanarBumpyMesh(radiusGrid, baseB, meanR, 1.0);
                    var attrsB = new ObjectAttributes { Name = "GaussDir_FitUnwrapBumpy" };
                    attrsB.AddToGroup(groupIndex);
                    attrsB.LayerIndex = planarLayer;
                    Guid meshId = doc.Objects.AddMesh(planarBumpy, attrsB);
                    ApplyTransparentMaterial(doc, meshId, Color.FromArgb(90, 200, 120), 0.5);

                    // 平面拟合模式保留圆柱：竖立在展开位置，顶端恰好被拟合曲面覆盖
                    double planarWidth = 2.0 * Math.PI * meanR;
                    double planarHeight = Math.PI * meanR;
                    double cellSize = planarWidth / Math.Max(1, gridNLon);
                    double planarCylRadius = Math.Max(1e-6, 0.4 * cellSize);
                    for (int k = 0; k < endpointPoints.Count; k++)
                    {
                        if (k >= cylIds.Count || k >= relationIds.Count)
                            break;
                        Point2d uv = UnwrapUV(endpointPoints[k] - sphereCenter);
                        double x = baseB.X + uv.X * planarWidth;
                        double y = baseB.Y + uv.Y * planarHeight;
                        double h = endpointPoints[k].DistanceTo(sphereCenter);
                        if (h < 1e-9)
                            continue;
                        var circle = new Circle(
                            new Plane(new Point3d(x, y, baseB.Z), Vector3d.ZAxis),
                            planarCylRadius);
                        var cyl = new Cylinder(circle, h);
                        Brep planarCylBrep = cyl.ToBrep(true, true);
                        if (planarCylBrep == null)
                            continue;
                        var pAttrs = new ObjectAttributes { Name = $"GaussDir_PlanarCyl_{k}" };
                        pAttrs.AddToGroup(groupIndex);
                        pAttrs.LayerIndex = planarCylLayer;
                        pAttrs.SetUserString("GaussDir_RelationId", relationIds[k]);
                        pAttrs.SetUserString("GaussDir_SrcCylId", cylIds[k].ToString());
                        // 平面圆柱同样携带 splat 索引，保证删除/亮显可独立反查高斯
                        pAttrs.SetUserString("GaussDir_SplatIndex",
                            (k * sampleStep).ToString());
                        pAttrs.SetUserString("GaussDir_ProxyIndex", k.ToString());
                        pAttrs.SetUserString("GaussDir_ProxyCloudId",
                            instance.ProxyObjectId.ToString());
                        Guid planarId = doc.Objects.AddBrep(planarCylBrep, pAttrs);
                        ApplyTransparentMaterial(doc, planarId,
                            Color.FromArgb(255, 140, 60), 0.35);

                        // 回写：3D 圆柱记录其平面圆柱 Id，形成双向关系
                        if (planarId != Guid.Empty)
                        {
                            var srcObj = doc.Objects.FindId(cylIds[k]);
                            if (srcObj != null)
                            {
                                srcObj.Attributes.SetUserString(
                                    "GaussDir_PlanarCylId", planarId.ToString());
                                srcObj.CommitChanges();
                            }
                        }
                    }

                    // 每个圆柱端点在起伏曲面上的对应位置（z = 该端点的径向距离）
                    var planarEndpointCloud = new PointCloud();
                    foreach (Point3d p in endpointPoints)
                    {
                        Point2d uv = UnwrapUV(p - sphereCenter);
                        planarEndpointCloud.Add(new Point3d(
                            baseB.X + uv.X * (2.0 * Math.PI * meanR),
                            baseB.Y + uv.Y * (Math.PI * meanR),
                            baseB.Z + p.DistanceTo(sphereCenter)));
                    }
                    var planarEndpointAttrs = new ObjectAttributes
                    {
                        Name = "GaussDir_FitUnwrapBumpy_Endpoints"
                    };
                    planarEndpointAttrs.AddToGroup(groupIndex);
                    planarEndpointAttrs.LayerIndex = planarLayer;
                    doc.Objects.AddPointCloud(planarEndpointCloud, planarEndpointAttrs);
                    RhinoApp.WriteLine(
                        $"平面起伏曲面已创建：宽 {2.0 * Math.PI * meanR:F3}，" +
                        $"高度起伏 [{minR:F4}, {maxR:F4}]（按端点径向场插值）");
                }
                else
                {
                    RhinoApp.WriteLine("端点径向场未成功，跳过平面起伏曲面");
                }
            }

            doc.Views.Redraw();
            doc.EndUndoRecord(undo);

            RhinoApp.WriteLine(
                $"方向分析完成：高斯总数 {splats.Length:N0}，映射圆柱 {created} 个" +
                $"（抽样步长 {sampleStep}，跳过 {skipped}）");
            RhinoApp.WriteLine(
                $"包围球：中心 ({sphereCenter.X:F3}, {sphereCenter.Y:F3}, {sphereCenter.Z:F3})，" +
                $"最小包裹半径 {enclosingRadius:F4}，调整后半径 {sphereRadius:F4}");
            return Result.Success;
        }

        /// <summary>
        /// 计算椭球长轴方向（最大 scale 对应的旋转矩阵列）、
        /// 长轴全长（2 × σ倍率 × 最大scale）与不透明度。
        /// </summary>
        private static Vector3d LongAxisDirection(Splat s, out double axisLength, out double opacity)
        {
            double w = s.RotW, x = s.RotX, y = s.RotY, z = s.RotZ;
            double qn = Math.Sqrt(w * w + x * x + y * y + z * z);
            if (qn > 1e-10) { w /= qn; x /= qn; y /= qn; z /= qn; }

            double m00 = 1 - 2 * (y * y + z * z);
            double m10 = 2 * (x * y + w * z);
            double m20 = 2 * (x * z - w * y);
            double m01 = 2 * (x * y - w * z);
            double m11 = 1 - 2 * (x * x + z * z);
            double m21 = 2 * (y * z + w * x);
            double m02 = 2 * (x * z + w * y);
            double m12 = 2 * (y * z - w * x);
            double m22 = 1 - 2 * (x * x + y * y);

            double sx = s.ScaleX, sy = s.ScaleY, sz = s.ScaleZ;
            Vector3d dir;
            double maxScale;
            if (sx >= sy && sx >= sz) { dir = new Vector3d(m00, m10, m20); maxScale = sx; }
            else if (sy >= sz) { dir = new Vector3d(m01, m11, m21); maxScale = sy; }
            else { dir = new Vector3d(m02, m12, m22); maxScale = sz; }

            if (!dir.Unitize())
                dir = Vector3d.XAxis;

            // 长轴全长（与 Create3dgsellipsoid 的椭球半轴 = scale × SigmaMultiplier 一致）
            axisLength = 2.0 * SigmaMultiplier * maxScale;

            opacity = MathUtil.Clamp(s.A / 255.0, 0.05, 1.0);
            return dir;
        }

        /// <summary>确保指定名称的图层存在并返回其索引。</summary>
        private static int EnsureLayer(RhinoDoc doc, string layerName, Color color)
        {
            int index = doc.Layers.Find(layerName, true);
            if (index >= 0)
                return index;
            return doc.Layers.Add(new Layer { Name = layerName, Color = color });
        }

        /// <summary>为对象附加指定颜色与透明度的材质。</summary>
        private static void ApplyTransparentMaterial(RhinoDoc doc, Guid objectId,
            Color color, double transparency)
        {
            if (objectId == Guid.Empty)
                return;
            int materialIndex = doc.Materials.Add();
            var material = doc.Materials[materialIndex];
            material.DiffuseColor = color;
            material.Transparency = MathUtil.Clamp01(transparency);
            material.CommitChanges();

            var rhinoObj = doc.Objects.FindId(objectId);
            if (rhinoObj != null)
            {
                rhinoObj.Attributes.MaterialSource = ObjectMaterialSource.MaterialFromObject;
                rhinoObj.Attributes.MaterialIndex = materialIndex;
                rhinoObj.CommitChanges();
            }
        }

        /// <summary>
        /// 把圆柱端点按方向分箱到经纬网格，得到"方向-半径场"：
        /// 每格存落入该方向的端点径向距离均值，空格由邻居迭代填充。
        /// </summary>
        private static bool BuildSphericalRadiiGrid(List<Point3d> endpoints, Point3d origin,
            int nLon, int nLat, out double[,] radiusGrid,
            out double minR, out double maxR, out double meanR)
        {
            radiusGrid = null;
            minR = double.MaxValue;
            maxR = 0.0;
            meanR = 0.0;
            if (endpoints.Count < 8)
                return false;

            var sum = new double[nLon, nLat];
            var count = new int[nLon, nLat];
            double radiusSum = 0.0;
            foreach (Point3d p in endpoints)
            {
                var d = p - origin;
                double r = d.Length;
                if (r < 1e-12 || !d.Unitize())
                    continue;
                double lon = Math.Atan2(d.Y, d.X);
                double lat = Math.Asin(MathUtil.Clamp(d.Z, -1.0, 1.0));
                int i = Math.Max(0, Math.Min(nLon - 1,
                    (int)(((lon + Math.PI) / (2.0 * Math.PI)) * nLon)));
                int j = Math.Max(0, Math.Min(nLat - 1,
                    (int)(((lat + Math.PI / 2.0) / Math.PI) * nLat)));
                sum[i, j] += r;
                count[i, j]++;
                if (r < minR) minR = r;
                if (r > maxR) maxR = r;
                radiusSum += r;
            }
            if (maxR <= 0.0)
                return false;
            meanR = radiusSum / endpoints.Count;

            radiusGrid = new double[nLon, nLat];
            for (int j = 0; j < nLat; j++)
            {
                for (int i = 0; i < nLon; i++)
                    radiusGrid[i, j] = count[i, j] > 0 ? sum[i, j] / count[i, j] : double.NaN;
            }

            // 空格填充：迭代用已填充的 4 邻域均值补（经度环绕、纬度截断）
            for (int pass = 0; pass < 8; pass++)
            {
                bool stillEmpty = false;
                var updated = (double[,])radiusGrid.Clone();
                for (int j = 0; j < nLat; j++)
                {
                    for (int i = 0; i < nLon; i++)
                    {
                        if (!double.IsNaN(radiusGrid[i, j]))
                            continue;
                        double s = 0.0;
                        int c = 0;
                        int iL = (i + nLon - 1) % nLon, iR = (i + 1) % nLon;
                        int jD = Math.Max(0, j - 1), jU = Math.Min(nLat - 1, j + 1);
                        if (!double.IsNaN(radiusGrid[iL, j])) { s += radiusGrid[iL, j]; c++; }
                        if (!double.IsNaN(radiusGrid[iR, j])) { s += radiusGrid[iR, j]; c++; }
                        if (!double.IsNaN(radiusGrid[i, jD])) { s += radiusGrid[i, jD]; c++; }
                        if (!double.IsNaN(radiusGrid[i, jU])) { s += radiusGrid[i, jU]; c++; }
                        if (c > 0) updated[i, j] = s / c;
                        else stillEmpty = true;
                    }
                }
                radiusGrid = updated;
                if (!stillEmpty)
                    break;
            }
            for (int j = 0; j < nLat; j++)
            {
                for (int i = 0; i < nLon; i++)
                {
                    if (double.IsNaN(radiusGrid[i, j]))
                        radiusGrid[i, j] = meanR;
                }
            }
            return true;
        }

        /// <summary>对方向-半径场做轻度平滑（自身权重 2，四邻域权重 1）。</summary>
        private static void SmoothRadiusGrid(double[,] grid, int passes)
        {
            int nLon = grid.GetLength(0), nLat = grid.GetLength(1);
            for (int pass = 0; pass < passes; pass++)
            {
                var src = (double[,])grid.Clone();
                for (int j = 0; j < nLat; j++)
                {
                    for (int i = 0; i < nLon; i++)
                    {
                        double s = src[i, j] * 2.0;
                        int c = 2;
                        s += src[(i + nLon - 1) % nLon, j]; c++;
                        s += src[(i + 1) % nLon, j]; c++;
                        s += src[i, Math.Min(nLat - 1, j + 1)]; c++;
                        s += src[i, Math.Max(0, j - 1)]; c++;
                        grid[i, j] = s / c;
                    }
                }
            }
        }

        /// <summary>方向网格 (i,j) 的单位方向（i 经向取格心，j 纬向含两极行）。</summary>
        private static Vector3d GridDirection(int i, int j, int nLon, int nLat)
        {
            double lon = -Math.PI + (2.0 * Math.PI) * ((i + 0.5) / nLon);
            double lat = -Math.PI / 2.0 + Math.PI * ((double)j / nLat);
            double cl = Math.Cos(lat);
            return new Vector3d(cl * Math.Cos(lon), cl * Math.Sin(lon), Math.Sin(lat));
        }

        /// <summary>
        /// 用方向-半径场生成封闭的起伏球面网格：每格顶点半径 = 场值，
        /// 两极各合成一个顶点，输出为封闭流形并保证法向朝外。
        /// </summary>
        private static Mesh BuildBumpySphereMesh(double[,] grid, Point3d origin)
        {
            int nLon = grid.GetLength(0), nLat = grid.GetLength(1);
            var mesh = new Mesh();

            double RowRadius(int j)
            {
                int jj = Math.Max(0, Math.Min(nLat - 1, j));
                double s = 0.0;
                for (int i = 0; i < nLon; i++)
                    s += grid[i, jj];
                return s / nLon;
            }

            int south = mesh.Vertices.Add(origin
                + GridDirection(0, 0, nLon, nLat) * RowRadius(0));
            var mid = new int[nLon, nLat - 1];
            for (int j = 1; j < nLat; j++)
            {
                for (int i = 0; i < nLon; i++)
                {
                    mid[i, j - 1] = mesh.Vertices.Add(origin
                        + GridDirection(i, j, nLon, nLat) * grid[i, j]);
                }
            }
            int north = mesh.Vertices.Add(origin
                + GridDirection(0, nLat, nLon, nLat) * RowRadius(nLat));

            for (int j = 0; j < nLat; j++)
            {
                for (int i = 0; i < nLon; i++)
                {
                    int i2 = (i + 1) % nLon;
                    if (j == 0)
                        mesh.Faces.AddFace(south, mid[i2, 0], mid[i, 0]);
                    else if (j == nLat - 1)
                        mesh.Faces.AddFace(mid[i, j - 1], mid[i2, j - 1], north);
                    else
                        mesh.Faces.AddFace(mid[i, j - 1], mid[i2, j - 1],
                            mid[i2, j], mid[i, j]);
                }
            }

            mesh.Normals.ComputeNormals();
            if (mesh.SolidOrientation() < 0)
                mesh.Flip(true, true, true);
            return mesh;
        }

        /// <summary>
        /// 平面映射模式下的起伏曲面：经纬展开为平面坐标（u,v），
        /// 高度 z 取对应方向的端点半径场值。
        /// </summary>
        private static Mesh BuildPlanarBumpyMesh(double[,] grid, Point3d baseCorner,
            double lateralScale, double heightScale)
        {
            int nLon = grid.GetLength(0), nLat = grid.GetLength(1);
            double width = 2.0 * Math.PI * lateralScale;
            double height = Math.PI * lateralScale;
            var mesh = new Mesh();
            var idx = new int[nLon, nLat + 1];
            for (int j = 0; j <= nLat; j++)
            {
                for (int i = 0; i < nLon; i++)
                {
                    double u = (i + 0.5) / nLon * width;
                    double v = (double)j / nLat * height;
                    idx[i, j] = mesh.Vertices.Add(baseCorner
                        + new Vector3d(u, v, grid[i, Math.Min(j, nLat - 1)] * heightScale));
                }
            }
            for (int j = 0; j < nLat; j++)
            {
                for (int i = 0; i < nLon; i++)
                {
                    int i2 = (i + 1) % nLon;
                    mesh.Faces.AddFace(idx[i, j], idx[i2, j], idx[i2, j + 1], idx[i, j + 1]);
                }
            }
            mesh.Normals.ComputeNormals();
            return mesh;
        }

        /// <summary>在指定角点创建球面的等距圆柱（经纬）展开平面。</summary>
        private static PlaneSurface CreateUnwrapPlane(Point3d baseCorner, double radius)
        {
            double width = 2.0 * Math.PI * radius;
            double height = Math.PI * radius;
            var plane = Plane.WorldXY;
            plane.Origin = baseCorner;
            return new PlaneSurface(plane, new Interval(0.0, width), new Interval(0.0, height));
        }

        /// <summary>
        /// 单位方向的等距圆柱投影：经度 → u∈[0,1]，纬度 → v∈[0,1]。
        /// </summary>
        private static Point2d UnwrapUV(Vector3d dir)
        {
            dir.Unitize();
            double lon = Math.Atan2(dir.Y, dir.X);
            double lat = Math.Asin(MathUtil.Clamp(dir.Z, -1.0, 1.0));
            return new Point2d((lon + Math.PI) / (2.0 * Math.PI),
                               (lat + Math.PI / 2.0) / Math.PI);
        }
    }
}
