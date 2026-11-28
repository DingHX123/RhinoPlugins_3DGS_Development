using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace RhinoPlugins_Development
{
    /// <summary>
    /// EraseGaussDirRelation：带半径的球形笔刷范围选择（与
    /// EraseSplatWithBrush 相同的交互方式）——视口中点击，删除笔刷范围内
    /// 全部关系链圆柱，并连带删除其"椭球-球内圆柱-平面圆柱"关系链上的
    /// 所有模型与对应高斯（即时生效，可连续刷除）；按 Enter/Esc 结束后
    /// 统一注册撤销、写修改缓存并重建代理点云。代理点云本身属于原模型，
    /// 不会被删除。
    /// </summary>
    public class EraseGaussDirRelationCommand : Command
    {
        public override string EnglishName => "EraseGaussDirRelation";

        /// <summary>笔刷取点：动态绘制红色圆形轮廓和半透明红色球体指示笔刷范围。</summary>
        private class BrushGetPoint : GetPoint
        {
            private readonly double _radius;

            public BrushGetPoint(double radius)
            {
                _radius = radius;
            }

            protected override void OnDynamicDraw(GetPointDrawEventArgs e)
            {
                base.OnDynamicDraw(e);
                Plane plane = e.Viewport.ConstructionPlane();
                plane.Origin = e.CurrentPoint;
                Circle circle = new Circle(plane, _radius);
                e.Display.DrawCircle(circle, System.Drawing.Color.Red, 2);
                e.Display.DrawSphere(new Sphere(e.CurrentPoint, _radius),
                    System.Drawing.Color.FromArgb(40, 255, 0, 0));
            }
        }

        /// <summary>关系链圆柱缓存项：包围盒中心用于笔刷距离判定。</summary>
        private struct RelationCylinder
        {
            public Guid Id;
            public Point3d Center;
            public string RelationId;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (SplatDisplayConduit.Instance == null || !SplatDisplayConduit.Instance.Enabled ||
                SplatDisplayConduit.Instance.Instances.Count == 0)
            {
                RhinoApp.WriteLine("Gaussian Splatting is not active. Please load a splat model first.");
                return Result.Failure;
            }

            // 与 EraseSplatWithBrush 相同：选择目标 splat 数据集
            SplatInstance targetInstance = SplatDisplayConduit.GetTargetInstance(
                doc, "Select splat proxy point cloud to erase relations from");
            if (targetInstance == null)
            {
                RhinoApp.WriteLine("No target splat dataset selected.");
                return Result.Failure;
            }

            Splat[] originalSplats = targetInstance.Splats;
            if (originalSplats == null || originalSplats.Length == 0)
            {
                RhinoApp.WriteLine("No splats loaded to edit.");
                return Result.Failure;
            }

            // 笔刷半径选项（与 EraseSplatWithBrush 一致）
            double radius = 1.0;
            OptionDouble radiusOption = new OptionDouble(radius, 0.01, 1000.0);
            GetOption option = new GetOption();
            option.SetCommandPrompt("Adjust eraser brush options");
            option.AcceptNothing(true);
            option.AddOptionDouble("Radius", ref radiusOption, "Eraser brush radius");

            GetResult optionResult;
            do
            {
                optionResult = option.Get();
                if (optionResult == GetResult.Cancel)
                    return Result.Cancel;
            }
            while (optionResult == GetResult.Option);

            radius = radiusOption.CurrentValue;
            double radiusSquared = radius * radius;
            Splat[] activeSplats = (Splat[])originalSplats.Clone();
            Guid proxyCloudId = targetInstance.ProxyObjectId;
            bool modified = false;
            int chainsDeleted = 0;

            // ---- 圆柱缓存：带 GaussDir_RelationId 的 Brep（3D 圆柱 + 平面圆柱），
            //      包围盒中心用于笔刷距离判定 ----
            var cache = new List<RelationCylinder>();
            foreach (var ro in doc.Objects)
            {
                string rid = ro.Attributes.GetUserString("GaussDir_RelationId");
                if (rid == null)
                    continue;
                if (!(ro.Geometry is Brep brep))
                    continue;
                cache.Add(new RelationCylinder
                {
                    Id = ro.Id,
                    Center = brep.GetBoundingBox(true).Center,
                    RelationId = rid
                });
            }
            if (cache.Count == 0)
            {
                RhinoApp.WriteLine("文档中没有可擦除的关系链圆柱（请先运行 AnalyzeGaussianDirections）");
                return Result.Nothing;
            }

            uint undo = doc.BeginUndoRecord("Erase GaussDir Relation");

            // ---- 循环笔刷擦除（每次点击立即生效，可连续操作） ----
            while (true)
            {
                var brushPoint = new BrushGetPoint(radius);
                brushPoint.SetCommandPrompt(
                    $"点击删除笔刷范围内的关系链圆柱（已删 {chainsDeleted} 条链，Radius={radius:F3}，Enter/Esc 结束）");
                brushPoint.AcceptNothing(true);

                if (brushPoint.Get() != GetResult.Point)
                    break;

                Point3d clickPoint = brushPoint.Point();

                // 命中：圆柱包围盒中心落在笔刷范围内
                var hitRelations = new HashSet<string>();
                var hitIds = new List<Guid>();
                for (int i = cache.Count - 1; i >= 0; i--)
                {
                    if (cache[i].Center.DistanceTo(clickPoint) <= radius)
                    {
                        hitRelations.Add(cache[i].RelationId);
                        hitIds.Add(cache[i].Id);
                        cache.RemoveAt(i);
                    }
                }
                if (hitIds.Count == 0)
                {
                    RhinoApp.WriteLine("  笔刷范围内没有关系链圆柱");
                    continue;
                }

                // 收集命中链的全部模型与对应高斯（绝对 splat 索引）
                var chainIds = new HashSet<Guid>(hitIds);
                var removeSplats = new HashSet<int>();
                foreach (var ro in doc.Objects)
                {
                    var attrs = ro.Attributes;
                    string rid = attrs.GetUserString("GaussDir_RelationId");
                    if (rid == null || !hitRelations.Contains(rid))
                        continue;
                    chainIds.Add(ro.Id);
                    if (int.TryParse(attrs.GetUserString("GaussDir_SplatIndex"), out int s))
                        removeSplats.Add(s);
                }

                // 立即删除链上全部模型
                doc.Objects.Delete(chainIds, true);
                chainsDeleted++;

                // 立即删除对应高斯并回填剩余对象索引（保持关系链有效）
                if (removeSplats.Count > 0)
                {
                    var kept = new List<Splat>();
                    var oldToNew = new Dictionary<int, int>();
                    for (int i = 0; i < activeSplats.Length; i++)
                    {
                        if (removeSplats.Contains(i))
                            continue;
                        oldToNew[i] = kept.Count;
                        kept.Add(activeSplats[i]);
                    }

                    int removedThisRound = activeSplats.Length - kept.Count;
                    activeSplats = kept.ToArray();
                    targetInstance.SetSplats(activeSplats);   // 即时生效（同笔刷）
                    modified = true;

                    foreach (var ro in doc.Objects)
                    {
                        var attrs = ro.Attributes;
                        string sIdx = attrs.GetUserString("GaussDir_SplatIndex");
                        if (sIdx == null)
                            continue;
                        if (int.TryParse(sIdx, out int oldS) &&
                            oldToNew.TryGetValue(oldS, out int newS))
                        {
                            attrs.SetUserString("GaussDir_SplatIndex", newS.ToString());
                            // 代理点云在命令结束时统一重建，缓存为剩余 splat 索引
                            attrs.SetUserString("GaussDir_ProxyIndex", newS.ToString());
                            ro.CommitChanges();
                        }
                    }

                    doc.Views.Redraw();
                    RhinoApp.WriteLine(
                        $"  已删除圆柱 {hitIds.Count} 根 / 关系链 {hitRelations.Count} 条 / " +
                        $"高斯 {removedThisRound}（剩余 {activeSplats.Length:N0}）");
                }
                else
                {
                    doc.Views.Redraw();
                    RhinoApp.WriteLine(
                        $"  已删除圆柱 {hitIds.Count} 根（链上无 GaussDir_SplatIndex 映射，" +
                        "高斯未删除——这些圆柱可能由旧版本 Analyze 生成，请重新运行分析）");
                }
            }

            doc.EndUndoRecord(undo);

            if (!modified)
            {
                RhinoApp.WriteLine("未删除任何内容");
                return Result.Nothing;
            }

            // ---- 结束统一：撤销注册 + 写修改缓存 + 重建代理点云 ----
            //（与 EraseSplatWithBrush 的收尾完全一致）
            string previousFilePath = doc.Objects.FindId(proxyCloudId)?
                .Attributes.GetUserString("SplatFilePath");
            SplatDisplayConduit.RegisterSplatsModifiedUndo(
                doc, "Erase GaussDir Relations", proxyCloudId,
                originalSplats, activeSplats, previousFilePath);

            string cachePath = SplatDisplayConduit.SaveModifiedSplatCache(
                proxyCloudId, activeSplats);

            Point3d p0 = Point3d.Unset, p1 = Point3d.Unset, p2 = Point3d.Unset;
            if (proxyCloudId != Guid.Empty)
            {
                try
                {
                    PointCloud cloud = new PointCloud();
                    int step = Math.Max(1, activeSplats.Length / 50000);
                    for (int i = 0; i < activeSplats.Length; i += step)
                    {
                        Splat splat = activeSplats[i];
                        cloud.Add(new Point3d(splat.X, splat.Y, splat.Z),
                            Color.FromArgb(splat.R, splat.G, splat.B));
                    }
                    while (cloud.Count < 3)
                        cloud.Add(new Point3d(0, 0, 0), Color.Black);

                    p0 = cloud[0].Location;
                    p1 = cloud[1].Location;
                    p2 = cloud[2].Location;

                    doc.Objects.Replace(proxyCloudId, cloud);
                    RhinoObject proxyObj = doc.Objects.FindId(proxyCloudId);
                    if (proxyObj != null)
                    {
                        if (!string.IsNullOrEmpty(cachePath))
                        {
                            proxyObj.Attributes.SetUserString("SplatFilePath", cachePath);
                            proxyObj.Attributes.SetUserString("IsModifiedSplat", "True");
                        }
                        proxyObj.Attributes.SetUserString("OrigP0",
                            SplatDisplayConduit.FormatPoint(p0));
                        proxyObj.Attributes.SetUserString("OrigP1",
                            SplatDisplayConduit.FormatPoint(p1));
                        proxyObj.Attributes.SetUserString("OrigP2",
                            SplatDisplayConduit.FormatPoint(p2));
                        proxyObj.CommitChanges();
                    }
                }
                catch (Exception ex)
                {
                    RhinoApp.WriteLine("更新代理点云失败: " + ex.Message);
                }

                targetInstance.SetSplats(activeSplats);
                if (p0 != Point3d.Unset)
                {
                    targetInstance.OrigP0 = p0;
                    targetInstance.OrigP1 = p1;
                    targetInstance.OrigP2 = p2;
                }
            }

            RhinoApp.WriteLine(
                $"擦除完成。剩余 splat：{activeSplats.Length:N0}" +
                $"（删除关系链 {chainsDeleted} 条）");
            doc.Views.Redraw();
            return Result.Success;
        }
    }
}
