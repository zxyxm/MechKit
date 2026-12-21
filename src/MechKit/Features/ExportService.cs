using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using MechKit.Core;

namespace MechKit.Features
{
    /// <summary>一种导出格式及其适用文档类型。</summary>
    internal sealed class ExportFormat
    {
        public ExportFormat(string extension, string displayName, bool part, bool assembly, bool drawing)
        {
            Extension = extension;
            DisplayName = displayName;
            ForPart = part;
            ForAssembly = assembly;
            ForDrawing = drawing;
        }

        public string Extension { get; private set; }

        public string DisplayName { get; private set; }

        public bool ForPart { get; private set; }

        public bool ForAssembly { get; private set; }

        public bool ForDrawing { get; private set; }

        public bool Supports(int docType)
        {
            switch (docType)
            {
                case SwUtils.DocPart:
                    return ForPart;
                case SwUtils.DocAssembly:
                    return ForAssembly;
                case SwUtils.DocDrawing:
                    return ForDrawing;
                default:
                    return false;
            }
        }

        public override string ToString()
        {
            return DisplayName;
        }
    }

    internal static class ExportFormats
    {
        public static readonly ExportFormat Pdf =
            new ExportFormat(".pdf", "PDF (.pdf，工程图)", false, false, true);

        public static readonly ExportFormat Dwg =
            new ExportFormat(".dwg", "DWG (.dwg)", false, false, true);

        public static readonly ExportFormat Dxf =
            new ExportFormat(".dxf", "DXF (.dxf)", false, false, true);

        public static readonly ExportFormat Step =
            new ExportFormat(".stp", "STEP (.stp)", true, true, false);

        public static readonly ExportFormat Iges =
            new ExportFormat(".igs", "IGES (.igs)", true, true, false);

        public static readonly ExportFormat Stl =
            new ExportFormat(".stl", "STL (.stl)", true, true, false);

        public static readonly ExportFormat[] All = { Pdf, Dwg, Dxf, Step, Iges, Stl };

        public static ExportFormat Find(string extension)
        {
            if (string.Equals(extension, ".step", StringComparison.OrdinalIgnoreCase))
            {
                return Step;
            }
            foreach (var format in All)
            {
                if (string.Equals(format.Extension, extension, StringComparison.OrdinalIgnoreCase))
                {
                    return format;
                }
            }

            return null;
        }
    }

    internal sealed class BatchExportOptions
    {
        public BatchExportOptions()
        {
            Files = new List<string>();
            Formats = new List<ExportFormat>();
            CreateReport = true;
            AutoPair = true;
        }

        public List<string> Files { get; private set; }

        public List<ExportFormat> Formats { get; private set; }

        /// <summary>源根目录，用于计算相对路径以保持目录结构。</summary>
        public string SourceRoot { get; set; }

        public string OutputFolder { get; set; }

        public bool KeepTree { get; set; }

        public bool Overwrite { get; set; }

        public bool CreateReport { get; set; }

        public bool AutoPair { get; set; }
    }

    internal sealed class BatchExportReport
    {
        public BatchExportReport()
        {
            Details = new List<ExportDetail>();
        }

        public int TotalFiles { get; set; }

        public int Exported { get; set; }

        public int Failed { get; set; }

        public int Skipped { get; set; }

        public bool Cancelled { get; set; }

        public List<ExportDetail> Details { get; private set; }

        public string ReportPath { get; set; }

        public string Summary()
        {
            var builder = new StringBuilder();
            builder.AppendFormat("共处理 {0} 个文件，导出 {1} 个结果。", TotalFiles, Exported);
            if (Failed > 0)
            {
                builder.AppendFormat(" 失败 {0} 个。", Failed);
            }

            if (Skipped > 0)
            {
                builder.AppendFormat(" 跳过 {0} 个。", Skipped);
            }

            if (Cancelled)
            {
                builder.Append(" 任务被取消。");
            }

            return builder.ToString();
        }
    }

    internal sealed class ExportDetail
    {
        public ExportDetail(string source, string target, bool success, string message, bool skipped = false)
        {
            Source = source;
            Target = target;
            Success = success;
            Message = message;
            Skipped = skipped;
        }

        public string Source { get; private set; }

        public string Target { get; private set; }

        public bool Success { get; private set; }

        public string Message { get; private set; }

        public bool Skipped { get; private set; }
    }

    /// <summary>
    /// 批量导出。SOLIDWORKS API 只能在其主线程调用，
    /// 因此这里全程在 UI 线程执行，由调用方通过 DoEvents + 取消标志保持响应。
    /// </summary>
    internal static class ExportService
    {
        public static string SaveActiveStepToDesktop(ModelDoc2 doc, bool requirePrintCompensation = false)
        {
            if (doc == null || !ExportFormats.Step.Supports(doc.GetType()))
                throw new InvalidOperationException("请先打开要导出的零件或装配体。");

            var desktop = System.Environment.GetFolderPath(System.Environment.SpecialFolder.DesktopDirectory);
            if (!Directory.Exists(desktop))
                throw new DirectoryNotFoundException("找不到当前用户的桌面文件夹。");

            var sourcePath = doc.GetPathName();
            var name = string.IsNullOrEmpty(sourcePath) ? doc.GetTitle() : Path.GetFileName(sourcePath);
            if (SwUtils.DocTypeFromPath(name) != 0)
                name = Path.GetFileNameWithoutExtension(name);
            foreach (var character in Path.GetInvalidFileNameChars())
                name = name.Replace(character, '_');
            name = name.Trim().TrimEnd('.');
            if (name.Length == 0) name = "模型";

            var printSuffix = PrintHoleCompensation.ExportSuffix(doc);
            if (requirePrintCompensation && printSuffix.Length == 0)
                throw new InvalidOperationException("请先为当前零件应用孔径补偿。");
            if (printSuffix.Length > 0 && name.EndsWith(printSuffix, StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - printSuffix.Length);

            var extension = ExportFormats.Step.Extension;
            var temporaryPath = Path.Combine(desktop, "MechKit-" + Guid.NewGuid().ToString("N") + extension);
            try
            {
                string message;
                if (!SaveExport(doc, temporaryPath, null, out message))
                    throw new InvalidOperationException(message);

                for (var index = 0; ; index++)
                {
                    var fileName = index == 0 ? name + printSuffix + extension
                        : string.Format("{0} ({1}){2}{3}", name, index, printSuffix, extension);
                    var target = Path.Combine(desktop, fileName);
                    try
                    {
                        File.Move(temporaryPath, target);
                        return target;
                    }
                    catch (IOException) when (File.Exists(target) || Directory.Exists(target))
                    {
                        // 文件已存在时由 File.Move 拒绝覆盖，继续试下一个序号。
                    }
                }
            }
            finally
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) { Log.Warn("清理 STP 临时文件失败：" + ex.Message); }
            }
        }

        public static BatchExportReport Run(ISldWorks swApp, BatchExportOptions options,
            Action<string> log, Func<bool> isCancelled, Action<int, int> onProgress = null)
        {
            var report = new BatchExportReport();
            var files = ResolveFiles(options.Files, options.AutoPair, log);
            report.TotalFiles = files.Count;

            if (options.Formats.Count == 0)
            {
                log("未选择导出格式。");
                return report;
            }

            if (string.IsNullOrEmpty(options.OutputFolder))
            {
                log("未指定输出目录。");
                return report;
            }

            AppPaths.Ensure(options.OutputFolder);

            var index = 0;
            var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                index++;
                if (onProgress != null)
                {
                    onProgress(index, files.Count);
                }

                if (isCancelled())
                {
                    report.Cancelled = true;
                    break;
                }

                var docType = SwUtils.DocTypeFromPath(file);
                if (docType == 0)
                {
                    report.Skipped++;
                    report.Details.Add(new ExportDetail(file, string.Empty, false, "不支持的文件类型", true));
                    log("跳过（类型不支持）：" + Path.GetFileName(file));
                    continue;
                }

                var formats = new List<ExportFormat>();
                foreach (var format in options.Formats)
                {
                    if (format.Supports(docType))
                    {
                        formats.Add(format);
                    }
                }

                if (formats.Count == 0)
                {
                    report.Skipped++;
                    report.Details.Add(new ExportDetail(file, string.Empty, false, "没有适用于该文档类型的格式", true));
                    log(string.Format("跳过（{0} 不支持所选格式）：{1}",
                        SwUtils.DocTypeName(docType), Path.GetFileName(file)));
                    continue;
                }

                var hadFailure = false;
                foreach (var format in formats)
                {
                    if (isCancelled())
                    {
                        report.Cancelled = true;
                        break;
                    }

                    var target = BuildTargetPath(options, file, format);
                    var message = string.Empty;
                    var success = false;

                    try
                    {
                        string previousSource;
                        if (targets.TryGetValue(target, out previousSource))
                        {
                            message = "输出文件名冲突，未覆盖：" + previousSource;
                        }
                        else if (!options.Overwrite && File.Exists(target))
                        {
                            message = "目标文件已存在，已跳过";
                            report.Skipped++;
                            report.Details.Add(new ExportDetail(file, target, false, message, true));
                            log("跳过：" + target);
                            continue;
                        }
                        else
                        {
                            targets.Add(target, file);
                            AppPaths.Ensure(Path.GetDirectoryName(target));
                            success = ExportOne(swApp, file, docType, format, target, out message);
                        }
                    }
                    catch (Exception ex)
                    {
                        message = ex.Message;
                        Log.Error("导出失败：" + file, ex);
                    }

                    report.Details.Add(new ExportDetail(file, target, success, message));

                    if (success)
                    {
                        report.Exported++;
                        log(string.Format("✓ {0} → {1}", Path.GetFileName(file), Path.GetFileName(target)));
                    }
                    else
                    {
                        hadFailure = true;
                        log(string.Format("✗ {0} → {1}：{2}",
                            Path.GetFileName(file), format.DisplayName,
                            string.IsNullOrEmpty(message) ? "导出失败" : message));
                    }
                }

                if (hadFailure)
                {
                    report.Failed++;
                }
            }

            if (options.CreateReport)
            {
                try
                {
                    report.ReportPath = WriteReport(report, options.OutputFolder);
                    log("导出报告：" + report.ReportPath);
                }
                catch (Exception ex)
                {
                    Log.Error("写导出报告失败", ex);
                }
            }

            return report;
        }

        private static bool ExportOne(ISldWorks swApp, string file, int docType, ExportFormat format,
            string target, out string message)
        {
            message = string.Empty;
            ModelDoc2 doc = null;
            var openedHere = false;

            try
            {
                doc = SwUtils.FindOpenDocument(swApp, file);
                if (doc == null)
                {
                    int openErrors = 0;
                    int openWarnings = 0;
                    doc = swApp.OpenDoc6(file, docType,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent, string.Empty,
                        ref openErrors, ref openWarnings) as ModelDoc2;
                    openedHere = doc != null;
                }

                if (doc == null)
                {
                    message = "无法打开文档";
                    return false;
                }

                // Cache only saved documents, including every referenced model.
                var configuration = SwUtils.ActiveConfigurationName(doc);
                var cachePath = BomAssets.AssetPath(file, configuration,
                    format == ExportFormats.Pdf ? "工程图" : "三维模型", format.Extension);
                var cacheable = format == ExportFormats.Step || format == ExportFormats.Pdf;
                var stamp = cacheable ? ExportStamp(swApp, file, configuration, format) : null;
                if (stamp != null && BomAssets.IsCurrent(cachePath, stamp))
                {
                    File.Copy(cachePath, target, true);
                    message = "源文件及引用未变更，复用资产";
                    return true;
                }
                object exportData = null;
                if (format == ExportFormats.Pdf)
                {
                    var pdfData = swApp.GetExportFileData((int)swExportDataFileType_e.swExportPdfData) as IExportPdfData;
                    if (pdfData != null)
                    {
                        pdfData.ViewPdfAfterSaving = false;
                        // 工程图默认导出全部图纸
                        pdfData.SetSheets((int)swExportDataSheetsToExport_e.swExportData_ExportAllSheets, null);
                        exportData = pdfData;
                    }
                }

                var ok = SaveExport(doc, target, exportData, out message);

                if (ok && stamp != null && stamp == ExportStamp(swApp, file, configuration, format))
                {
                    try
                    {
                        BomAssets.Write(cachePath, File.ReadAllBytes(target));
                        BomAssets.MarkCurrent(cachePath, stamp);
                    }
                    catch (Exception ex) { Log.Warn("导出成功，但资产缓存保存失败：" + ex.Message); }
                }
                return ok;
            }
            finally
            {
                if (openedHere && doc != null)
                {
                    try
                    {
                        swApp.CloseDoc(doc.GetTitle());
                    }
                    catch
                    {
                        // 忽略关闭异常
                    }
                }

                PropertyService.Release(doc);
            }
        }

        private static bool SaveExport(ModelDoc2 doc, string target, object exportData, out string message)
        {
            var extension = doc.Extension;
            if (extension == null)
            {
                message = "无法访问文档扩展接口";
                return false;
            }

            int errors = 0;
            int warnings = 0;
            // 避免仅导出用户当前选中的面或实体。
            doc.ClearSelection2(true);
            var ok = extension.SaveAs3(target,
                (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                exportData, null, ref errors, ref warnings);
            message = ok ? string.Empty : DescribeSaveAsError(errors);
            return ok;
        }

        private static bool IsExportPreference(string name)
        {
            return name.IndexOf("export", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("step", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("pdf", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExportStamp(ISldWorks app, string file, string configuration, ExportFormat format)
        {
            try
            {
                var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { file };
                var dependencies = app.GetDocumentDependencies2(file, true, true, false) as Array;
                if (dependencies == null)
                {
                    if (!string.Equals(Path.GetExtension(file), ".sldprt", StringComparison.OrdinalIgnoreCase)) return null;
                    dependencies = new string[0];
                }
                if (dependencies.Length % 2 != 0) return null;
                for (var i = 1; i < dependencies.Length; i += 2)
                {
                    var dependency = dependencies.GetValue(i) as string;
                    if (string.IsNullOrEmpty(dependency) || !File.Exists(dependency)) return null;
                    paths.Add(dependency);
                }
                var stamp = new StringBuilder("MechKit-assets-v1\n" + configuration + "\n" + format.Extension);
                // Export preferences affect geometry, units, fonts and PDF quality.
                foreach (swUserPreferenceIntegerValue_e preference in Enum.GetValues(typeof(swUserPreferenceIntegerValue_e)))
                    if (IsExportPreference(preference.ToString())) stamp.Append("|i").Append((int)preference).Append('=').Append(app.GetUserPreferenceIntegerValue((int)preference));
                foreach (swUserPreferenceToggle_e preference in Enum.GetValues(typeof(swUserPreferenceToggle_e)))
                    if (IsExportPreference(preference.ToString())) stamp.Append("|t").Append((int)preference).Append('=').Append(app.GetUserPreferenceToggle((int)preference));
                foreach (swUserPreferenceDoubleValue_e preference in Enum.GetValues(typeof(swUserPreferenceDoubleValue_e)))
                    if (IsExportPreference(preference.ToString())) stamp.Append("|d").Append((int)preference).Append('=').Append(app.GetUserPreferenceDoubleValue((int)preference).ToString("R", CultureInfo.InvariantCulture));
                foreach (swUserPreferenceStringValue_e preference in Enum.GetValues(typeof(swUserPreferenceStringValue_e)))
                    if (IsExportPreference(preference.ToString())) stamp.Append("|s").Append((int)preference).Append('=').Append(app.GetUserPreferenceStringValue((int)preference));
                foreach (var path in paths)
                {
                    var open = app.GetOpenDocumentByName(path) as ModelDoc2;
                    if (open != null && open.GetSaveFlag()) return null;
                    stamp.Append("\n").Append(path.ToUpperInvariant()).Append(':').Append(BomAssets.Stamp(path));
                    if (open != null) stamp.Append(':').Append(SwUtils.ActiveConfigurationName(open));
                }
                return BomAssets.Hash(Encoding.UTF8.GetBytes(stamp.ToString()));
            }
            catch (Exception ex) { Log.Warn("资产版本无法校验，本次重新导出：" + ex.Message); return null; }
        }

        private static string DescribeSaveAsError(int errors)
        {
            if (errors == 0)
            {
                return "SOLIDWORKS 未能保存该文件";
            }

            try
            {
                return string.Format("SOLIDWORKS 返回错误码 {0}（{1}）", errors,
                    Enum.GetName(typeof(swFileSaveError_e), errors) ?? "未知错误");
            }
            catch
            {
                return "SOLIDWORKS 返回错误码 " + errors;
            }
        }

        private static string BuildTargetPath(BatchExportOptions options, string file, ExportFormat format)
        {
            var name = Path.GetFileNameWithoutExtension(file) + format.Extension;
            var directory = options.OutputFolder;

            if (options.KeepTree && !string.IsNullOrEmpty(options.SourceRoot))
            {
                var relative = GetRelativeDirectory(options.SourceRoot, file);
                if (!string.IsNullOrEmpty(relative))
                {
                    directory = Path.Combine(directory, relative);
                }
            }

            return Path.Combine(directory, name);
        }

        private static string GetRelativeDirectory(string root, string file)
        {
            try
            {
                var normalizedRoot = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                var directory = Path.GetDirectoryName(file);
                if (string.IsNullOrEmpty(directory))
                {
                    return string.Empty;
                }

                if (string.Equals(directory.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase)) return string.Empty;

                if (directory.Length >= normalizedRoot.Length &&
                    directory.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return directory.Substring(normalizedRoot.Length);
                }

                // 不是同一颗子树时退回为文件名所在目录
                return Path.GetFileName(directory);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string WriteReport(BatchExportReport report, string outputFolder)
        {
            var path = Path.Combine(outputFolder,
                string.Format("导出报告-{0:yyyyMMdd-HHmmss}.csv", DateTime.Now));

            var builder = new StringBuilder();
            builder.AppendLine("源文件,目标文件,结果,说明");
            foreach (var detail in report.Details)
            {
                builder.Append(Csv(detail.Source)).Append(',')
                       .Append(Csv(detail.Target)).Append(',')
                       .Append(detail.Skipped ? "跳过" : detail.Success ? "成功" : "失败").Append(',')
                       .Append(Csv(detail.Message)).AppendLine();
            }

            builder.AppendLine();
            builder.AppendLine(Csv(report.Summary()));

            // 带 BOM，Excel 打开中文不乱码
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(true));
            return path;
        }

        private static string Csv(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0)
            {
                return value;
            }

            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        /// <summary>补齐同目录同名的模型与工程图，并按完整路径去重。</summary>
        public static List<string> ResolveFiles(IEnumerable<string> sources, bool autoPair, Action<string> log)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in sources)
            {
                if (string.IsNullOrWhiteSpace(source) || !SwUtils.IsSolidWorksFile(source))
                {
                    continue;
                }

                var file = Path.GetFullPath(source);
                if (seen.Add(file)) result.Add(file);
                if (!autoPair || !File.Exists(file)) continue;

                var type = SwUtils.DocTypeFromPath(file);
                var extensions = type == SwUtils.DocDrawing
                    ? new[] { ".sldprt", ".sldasm" } : new[] { ".slddrw" };
                var found = false;
                foreach (var extension in extensions)
                {
                    var companion = Path.ChangeExtension(file, extension);
                    if (!File.Exists(companion)) continue;
                    found = true;
                    if (seen.Add(companion))
                    {
                        result.Add(companion);
                        log("自动匹配：" + companion);
                    }
                }
                if (!found) log("未找到同目录同名的配套" +
                    (type == SwUtils.DocDrawing ? "模型：" : "工程图：") + file);
            }
            return result;
        }

        /// <summary>按扩展名和类型筛选出可导出的文件。</summary>
        public static List<string> CollectFiles(IEnumerable<string> folders, bool recursive, int docTypeFilter)
        {
            var result = new List<string>();
            foreach (var folder in folders)
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (var file in Directory.GetFiles(folder, "*.*", option))
                {
                    var docType = SwUtils.DocTypeFromPath(file);
                    if (docType == 0)
                    {
                        continue;
                    }

                    if (docTypeFilter != 0 && docType != docTypeFilter)
                    {
                        continue;
                    }

                    result.Add(file);
                }
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        public static string DescribeCount(int count)
        {
            return string.Format(CultureInfo.CurrentCulture, "{0} 个文件", count);
        }
    }
}
