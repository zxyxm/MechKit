using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using MechKit.Core;

namespace MechKit.Features
{
    internal static class PrintHoleCompensation
    {
        private const string FeaturePrefix = "MechKit 3D打印孔径补偿";
        private const double FullCircle = 2 * Math.PI;
        private const double AngularTolerance = 1e-5;

        public static string EnlargeCopy(ISldWorks app, decimal increaseMm, out int count)
        {
            var source = SwUtils.ActiveDoc(app);
            ValidateSource(source, increaseMm);
            var sourcePath = source.GetPathName();
            if (SwUtils.DocTypeFromPath(sourcePath) != SwUtils.DocPart || !File.Exists(sourcePath))
                throw new InvalidOperationException("请先将原零件保存为 SLDPRT 文件。");

            var directory = Path.GetDirectoryName(sourcePath);
            var name = Path.GetFileNameWithoutExtension(sourcePath);
            var suffix = FormatSuffix((double)increaseMm);
            var temporary = Path.Combine(directory, "MechKit-" + Guid.NewGuid().ToString("N") + ".SLDPRT");
            string target = null;
            ModelDoc2 copy = null;
            var saved = false;
            try
            {
                int errors = 0, warnings = 0;
                const int silent = (int)swSaveAsOptions_e.swSaveAsOptions_Silent;
                if (!source.Extension.SaveAs3(temporary, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    silent | (int)swSaveAsOptions_e.swSaveAsOptions_Copy, null, null, ref errors, ref warnings))
                    throw new InvalidOperationException("无法创建零件副本，SolidWorks 错误码 " + errors);

                for (var index = 0; ; index++)
                {
                    var fileName = index == 0 ? name + suffix : string.Format("{0} ({1}){2}", name, index, suffix);
                    var candidate = Path.Combine(directory, fileName + ".SLDPRT");
                    try
                    {
                        File.Move(temporary, candidate);
                        target = candidate;
                        break;
                    }
                    catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        // File.Move protects existing copies from concurrent writes.
                    }
                }

                copy = app.OpenDoc6(target, SwUtils.DocPart, (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                    SwUtils.ActiveConfigurationName(source), ref errors, ref warnings) as ModelDoc2;
                if (copy == null || !string.Equals(copy.GetPathName(), target, StringComparison.OrdinalIgnoreCase) ||
                    app.ActivateDoc3(target, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors) == null ||
                    !string.Equals(SwUtils.ActiveDoc(app)?.GetPathName(), target, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("无法打开并激活打印副本，SolidWorks 错误码 " + errors);

                count = Enlarge(copy, increaseMm);
                if (!copy.Save3(silent, ref errors, ref warnings))
                    throw new InvalidOperationException("无法保存扩孔后的副本，SolidWorks 错误码 " + errors);
                saved = true;
                return target;
            }
            finally
            {
                TryDelete(temporary);
                if (!saved && target != null)
                {
                    try
                    {
                        if (copy != null && string.Equals(copy.GetPathName(), target, StringComparison.OrdinalIgnoreCase))
                            app.CloseDoc(copy.GetTitle());
                        int error = 0;
                        app.ActivateDoc3(sourcePath, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
                    }
                    catch (Exception ex) { Log.Warn("恢复原零件失败：" + ex.Message); }
                    TryDelete(target);
                }
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) { Log.Warn("清理打印副本失败：" + path + "，" + ex.Message); }
        }

        private static void ValidateSource(ModelDoc2 model, decimal increaseMm)
        {
            if (!(model is PartDoc)) throw new InvalidOperationException("请先打开要补偿孔径的零件。");
            if (increaseMm <= 0) throw new ArgumentOutOfRangeException(nameof(increaseMm));
            if (FindFeature(model) != null)
                throw new InvalidOperationException("零件已有打印孔径补偿。请打开原零件创建另一种尺寸的副本。");
        }

        public static int Enlarge(ModelDoc2 model, decimal increaseMm)
        {
            ValidateSource(model, increaseMm);
            var part = (PartDoc)model;

            var faces = PlateMath.Items<Body2>(part.GetBodies2((int)swBodyType_e.swSolidBody, false))
                .SelectMany(FindBoreFaces).ToArray();
            if (faces.Length == 0)
                throw new InvalidOperationException("未找到可补偿的圆柱孔壁。");

            var selection = (SelectionMgr)model.SelectionManager;
            selection.SuspendSelectionList();
            Feature feature = null;
            try
            {
                var selectData = selection.CreateSelectData();
                selectData.Mark = 1;
                var items = faces.Select(face => new DispatchWrapper(face)).ToArray();
                if (selection.AddSelectionListObjects(items, selectData) != faces.Length ||
                    selection.GetSelectedObjectCount2(1) != faces.Length)
                    throw new InvalidOperationException("无法选中全部圆柱孔壁。");

                // API uses metres and a radial offset. Reverse direction removes material from bores.
                var radiusOffset = (double)increaseMm / 2000;
                feature = model.FeatureManager.InsertMoveFace3((int)swMoveFaceType_e.swMoveFaceTypeOffset,
                    true, 0, radiusOffset, null, null, (int)swEndConditions_e.swEndCondBlind, 0);
                if (feature == null || feature.GetErrorCode2(out _) != 0)
                    throw new InvalidOperationException("SolidWorks 无法完成孔径补偿。请尝试减小增量。");

                feature.Name = FeaturePrefix;
                if (!HasFeatureName(feature))
                    throw new InvalidOperationException("无法记录打印孔径补偿特征。");
                return faces.Length;
            }
            catch
            {
                if (feature != null)
                {
                    model.ClearSelection2(true);
                    if (!feature.Select2(false, 0) || !model.Extension.DeleteSelection2(0))
                        throw new InvalidOperationException("补偿失败且无法移除新特征，请在 SolidWorks 中撤销本次操作。");
                }
                throw;
            }
            finally
            {
                selection.ResumeSelectionList2(false);
                model.GraphicsRedraw2();
            }
        }

        public static string ExportSuffix(ModelDoc2 model)
        {
            if (!(model is PartDoc)) return string.Empty;
            var feature = FindFeature(model);
            if (feature == null || feature.IsSuppressed()) return string.Empty;

            var data = feature.GetDefinition() as MoveFaceFeatureData;
            if (feature.GetErrorCode2(out _) != 0 || data == null || !data.ReverseDirection ||
                data.MoveType != (int)swMoveFaceType_e.swMoveFaceTypeOffset || data.Distance <= 0)
                throw new InvalidOperationException("孔径补偿特征无效，请在导出前检查该特征。");
            return FormatSuffix(data.Distance * 2000);
        }

        private static string FormatSuffix(double increaseMm)
        {
            return "_" + increaseMm.ToString("0.######", CultureInfo.InvariantCulture) + "mm";
        }

        private static Feature FindFeature(ModelDoc2 model)
        {
            for (var feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
                if (HasFeatureName(feature) && feature.GetTypeName2() == "MoveFace") return feature;
            return null;
        }

        private static bool HasFeatureName(Feature feature)
        {
            return string.Equals(feature.Name, FeaturePrefix, StringComparison.Ordinal);
        }

        private static IEnumerable<Face2> FindBoreFaces(Body2 body)
        {
            var candidates = new Dictionary<Face2, Surface>();
            foreach (var face in PlateMath.Items<Face2>(body.GetFaces()))
            {
                var surface = face.GetSurface() as Surface;
                if (surface != null && surface.IsCylinder() && face.FaceInSurfaceSense())
                    candidates.Add(face, surface);
            }

            var remaining = new HashSet<Face2>(candidates.Keys);
            foreach (var first in candidates.Keys)
            {
                if (!remaining.Remove(first)) continue;
                var cylinder = (double[])candidates[first].CylinderParams;
                var group = new List<Face2> { first };
                for (var i = 0; i < group.Count; i++)
                {
                    // Imported bores can have several faces joined along straight axial seams.
                    foreach (var edge in PlateMath.Items<Edge>(group[i].GetEdges()))
                    {
                        if (!(edge.GetCurve() is Curve curve) || !curve.IsLine()) continue;
                        foreach (var neighbour in PlateMath.Items<Face2>(edge.GetTwoAdjacentFaces2()))
                        {
                            if (remaining.Contains(neighbour) &&
                                SameCylinder(cylinder, (double[])candidates[neighbour].CylinderParams))
                            {
                                remaining.Remove(neighbour);
                                group.Add(neighbour);
                            }
                        }
                    }
                }

                if (CoversCircle(group, candidates, cylinder))
                    foreach (var face in group) yield return face;
            }
        }

        private static bool SameCylinder(double[] first, double[] second)
        {
            var axis = new[] { first[3], first[4], first[5] };
            var otherAxis = new[] { second[3], second[4], second[5] };
            var delta = new[] { second[0] - first[0], second[1] - first[1], second[2] - first[2] };
            var radial = PlateMath.Cross(axis, delta);
            return Math.Abs(first[6] - second[6]) < PlateMath.Epsilon && PlateMath.Parallel(axis, otherAxis) &&
                PlateMath.Dot(radial, radial) < PlateMath.Epsilon * PlateMath.Epsilon;
        }

        private static bool CoversCircle(List<Face2> group, Dictionary<Face2, Surface> surfaces, double[] cylinder)
        {
            var axis = new[] { cylinder[3], cylinder[4], cylinder[5] };
            var intervals = new List<(double Start, double End)>();
            double[] reference = null;
            foreach (var face in group)
            {
                var bounds = (double[])face.GetUVBounds();
                var width = bounds[1] - bounds[0];
                if (width >= FullCircle - AngularTolerance) return true;
                if (group.Count == 1) return false;

                var point = (double[])surfaces[face].Evaluate((bounds[0] + bounds[1]) / 2, bounds[2], 0, 0);
                var vector = new[] { point[0] - cylinder[0], point[1] - cylinder[1], point[2] - cylinder[2] };
                var normal = PlateMath.Cross(axis, vector);
                if (reference == null) reference = normal;
                var angle = Math.Atan2(PlateMath.Dot(axis, PlateMath.Cross(reference, normal)), PlateMath.Dot(reference, normal));
                var start = (angle - width / 2 + FullCircle) % FullCircle;
                var end = start + width;
                intervals.Add((start, Math.Min(end, FullCircle)));
                if (end > FullCircle) intervals.Add((0, end - FullCircle));
            }

            double covered = 0;
            foreach (var interval in intervals.OrderBy(value => value.Start))
            {
                if (interval.Start > covered + AngularTolerance) return false;
                covered = Math.Max(covered, interval.End);
            }
            return covered >= FullCircle - AngularTolerance;
        }
    }
}
