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
    /// HighlightGaussDirRelation：在高斯方向分析产物中选取任意一者——
    /// 3D 球内圆柱、平面模式圆柱、起伏拟合面（带关系串的对象），
    /// 或代理点云上的某个点——同一"椭球-球内圆柱-平面圆柱"关系链中的
    /// 模型统一亮显，并按 splat 数据创建/复用源椭球（红色）参与亮显。
    /// </summary>
    public class HighlightGaussDirRelationCommand : Command
    {
        public override string EnglishName => "HighlightGaussDirRelation";

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var go = new GetObject();
            go.SetCommandPrompt("选取圆柱 / 起伏面 / 平面圆柱 / 代理点云上的点，亮显整条关系链");
            go.GeometryFilter = ObjectType.Brep | ObjectType.PointSet;
            go.EnablePreSelect(true, true);
            if (go.Get() != GetResult.Object)
                return Result.Cancel;

            ObjRef objRef = go.Object(0);
            RhinoObject picked = objRef.Object();
            if (picked == null)
                return Result.Failure;

            string relationId = picked.Attributes.GetUserString("GaussDir_RelationId");
            int proxyIndex = -1;
            int.TryParse(picked.Attributes.GetUserString("GaussDir_ProxyIndex"),
                out proxyIndex);

            Guid proxyCloudId = Guid.Empty;
            var related = new List<RhinoObject>();

            if (!string.IsNullOrEmpty(relationId))
            {
                // 圆柱 / 平面圆柱 / 带关系串的拟合面：按关系 Id 找同链对象
                Guid.TryParse(picked.Attributes.GetUserString("GaussDir_ProxyCloudId"),
                    out proxyCloudId);
                foreach (var ro in doc.Objects)
                {
                    if (ro.Attributes.GetUserString("GaussDir_RelationId") == relationId)
                        related.Add(ro);
                }
            }
            else if (picked.Geometry is PointCloud proxyPc)
            {
                // 代理点云：用拾取点（或点云中心）反查最近点索引，再找关系链
                Point3d hit = objRef.Point() != null ? objRef.Point().Location : Point3d.Unset;
                if (!hit.IsValid)
                    hit = proxyPc.GetBoundingBox(true).Center;
                proxyIndex = proxyPc.ClosestPoint(hit);
                proxyCloudId = picked.Id;
                string wanted = proxyIndex.ToString();
                foreach (var ro in doc.Objects)
                {
                    if (ro.Attributes.GetUserString("GaussDir_ProxyIndex") == wanted)
                    {
                        related.Add(ro);
                        if (relationId == null)
                            relationId = ro.Attributes.GetUserString("GaussDir_RelationId");
                    }
                }
            }
            else
            {
                RhinoApp.WriteLine(
                    "所选对象不包含高斯方向关系信息（请选取圆柱、起伏面、平面圆柱或代理点云上的点）");
                return Result.Nothing;
            }

            foreach (var ro in related)
                ro.Highlight(true);

            // 代理点云：亮显对应点
            if (proxyIndex >= 0 && proxyCloudId != Guid.Empty)
            {
                var cloudObj = doc.Objects.FindId(proxyCloudId);
                cloudObj?.SelectSubObject(
                    new ComponentIndex(ComponentIndexType.PointCloudPoint, proxyIndex),
                    true, true);
            }

            // 源椭球：按 splat 数据创建（或复用已生成的）并红色亮显
            CreateSourceEllipsoid(doc, proxyCloudId, proxyIndex);

            doc.Views.Redraw();
            RhinoApp.WriteLine(
                $"关系链亮显：{related.Count} 个对象" +
                (proxyIndex >= 0 ? $"（splat 代理点 {proxyIndex}）" : ""));
            return Result.Success;
        }

        /// <summary>
        /// 按代理点对应的 splat 创建源椭球（3σ，与渲染约定一致）；
        /// 已创建过则直接复用并亮显。
        /// </summary>
        private void CreateSourceEllipsoid(RhinoDoc doc, Guid proxyCloudId, int proxyIndex)
        {
            if (proxyIndex < 0 || proxyCloudId == Guid.Empty)
                return;

            SplatInstance instance = SplatDisplayConduit.Instance?.Instances
                .Find(x => x.ProxyObjectId == proxyCloudId);
            if (instance == null || instance.Splats == null || instance.Splats.Length == 0)
            {
                RhinoApp.WriteLine("未找到渲染管线 splat 数据，跳过源椭球亮显");
                return;
            }

            RhinoObject cloudObj = doc.Objects.FindId(proxyCloudId);
            int cloudCount = (cloudObj?.Geometry as PointCloud)?.Count ?? 0;
            int sampleStep = Math.Max(1, (int)Math.Ceiling(
                (double)instance.Splats.Length / Math.Max(1, cloudCount)));
            int splatIndex = proxyIndex * sampleStep;
            if (splatIndex < 0 || splatIndex >= instance.Splats.Length)
            {
                RhinoApp.WriteLine("代理点超出 splat 范围，跳过源椭球亮显");
                return;
            }

            // 已创建过则直接亮显
            string sourceKey = proxyCloudId + ":" + splatIndex;
            foreach (var ro in doc.Objects)
            {
                if (ro.Attributes.GetUserString("GaussDir_SourceOf") == sourceKey)
                {
                    ro.Highlight(true);
                    return;
                }
            }

            GaussianPoint gp = Create3dgsellipsoid.SplatToGaussianPoint(
                instance.Splats[splatIndex]);
            var center = new Point3d(instance.Splats[splatIndex].X,
                instance.Splats[splatIndex].Y, instance.Splats[splatIndex].Z);
            Brep ellipsoid = Create3dgsellipsoid.CreateEllipsoidBrep(
                gp, center, 3.0, false);
            if (ellipsoid == null)
                return;

            int layerIndex = EnsureLayer(doc, "GaussDir_07_SourceEllipsoids",
                Color.FromArgb(220, 60, 60));
            var attrs = new ObjectAttributes
            {
                Name = $"GaussDir_SourceEllipsoid_{splatIndex}",
                LayerIndex = layerIndex
            };
            attrs.SetUserString("GaussDir_SourceOf", sourceKey);
            attrs.SetUserString("GaussDir_ProxyIndex", proxyIndex.ToString());
            Guid id = doc.Objects.AddBrep(ellipsoid, attrs);
            ApplyTransparentMaterial(doc, id, Color.FromArgb(220, 60, 60), 0.3);
            doc.Objects.FindId(id)?.Highlight(true);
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
    }
}
