using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ImportAutoSorter
{
    /// <summary>
    /// .unitypackage の通常インポートを検知し、新規追加されたアセット群だけを抽出して確認ウィンドウへ渡す。
    /// スクリプト同梱時のドメインリロード対策として、インポート中の状態は SessionState に保持する。
    /// </summary>
    [InitializeOnLoad]
    internal static class ImportAutoSorterWatcher
    {
        private const string KeyActive = "ImportAutoSorter.Active";
        private const string KeyPendingComplete = "ImportAutoSorter.PendingComplete";
        private const string KeyPackage = "ImportAutoSorter.Package";
        private const string KeyPreFolders = "ImportAutoSorter.PreFolders";
        private const string KeyPreRootFiles = "ImportAutoSorter.PreRootFiles";
        private const string KeyPreMatFolders = "ImportAutoSorter.PreMatFolders";
        private const string KeyImported = "ImportAutoSorter.Imported";
        private const string KeyLastMoves = "ImportAutoSorter.LastMoves";
        private const string KeyLastMovesCount = "ImportAutoSorter.LastMovesCount";

        // インポート中の追記をメモリ上でバッファリングし、ドメインリロード直前または完了時にまとめて SessionState へ反映する
        private static readonly HashSet<string> importedBuffer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool importedBufferDirty;

        private static readonly string[] ProtectedRootFolders =
        {
            "Assets/Plugins",
            "Assets/Gizmos",
            "Assets/StreamingAssets",
            "Assets/Editor Default Resources",
            "Assets/Editor",
            "Assets/Resources",
            "Assets/WebGLTemplates",
            "Assets/Standard Assets",
            "Assets/Pro Standard Assets",
        };

        [Serializable]
        private class StringListWrapper
        {
            public List<string> items = new List<string>();
        }

        static ImportAutoSorterWatcher()
        {
            AssetDatabase.importPackageStarted -= OnImportStarted;
            AssetDatabase.importPackageCompleted -= OnImportCompleted;
            AssetDatabase.importPackageCancelled -= OnImportCancelled;
            AssetDatabase.importPackageFailed -= OnImportFailed;

            AssetDatabase.importPackageStarted += OnImportStarted;
            AssetDatabase.importPackageCompleted += OnImportCompleted;
            AssetDatabase.importPackageCancelled += OnImportCancelled;
            AssetDatabase.importPackageFailed += OnImportFailed;

            AssemblyReloadEvents.beforeAssemblyReload -= FlushImportedBuffer;
            AssemblyReloadEvents.beforeAssemblyReload += FlushImportedBuffer;

            // スクリプト同梱パッケージで完了直後にドメインリロードが起きた場合も確認画面を再開する
            if (SessionState.GetBool(KeyPendingComplete, false) || !string.IsNullOrEmpty(SessionState.GetString(KeyCompletedQueue, "")))
                ScheduleProcessCompletedImport();
        }

        private static void OnImportStarted(string packageName)
        {
            ClearSession();
            if (!ImportAutoSorterSettings.Data.enabled) return;

            var existingFolders = new List<string>();
            var existingRootFiles = new List<string>();
            if (!TrySnapshotExistingAssets(existingFolders, existingRootFiles))
            {
                Debug.LogWarning("[ImportAutoSorter] インポート前のフォルダ一覧の取得に失敗したため、安全のため今回の自動振り分けをスキップします。");
                ClearSession();
                return;
            }

            var preMatFolders = SnapshotMaterialOnlyCandidateFolders(existingFolders, ImportAutoSorterSettings.Data);

            SessionState.SetString(KeyPreFolders, SerializeList(existingFolders));
            SessionState.SetString(KeyPreRootFiles, SerializeList(existingRootFiles));
            SessionState.SetString(KeyPreMatFolders, SerializeList(preMatFolders));
            SessionState.SetString(KeyPackage, packageName ?? "");
            SessionState.SetString(KeyImported, SerializeList(new List<string>()));
            SessionState.SetBool(KeyActive, true);
        }

        // 例外で途中停止して不完全なスナップショットにならないよう、安全に全フォルダとAssets直下ファイルを列挙する
        private static bool TrySnapshotExistingAssets(List<string> folders, List<string> rootFiles)
        {
            if (!Directory.Exists("Assets")) return true;
            try
            {
                var rootInfo = new DirectoryInfo("Assets");
                foreach (var f in rootInfo.EnumerateFiles())
                {
                    if (f.Name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsUnityIgnoredEntry(f.Name)) continue;
                    rootFiles.Add("Assets/" + f.Name);
                }
                var stack = new Stack<(DirectoryInfo dir, string assetPath)>();
                stack.Push((rootInfo, "Assets"));
                while (stack.Count > 0)
                {
                    var (dir, assetPath) = stack.Pop();
                    foreach (var sub in dir.EnumerateDirectories())
                    {
                        if (IsUnityIgnoredEntry(sub.Name)) continue;
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        var norm = assetPath + "/" + sub.Name;
                        folders.Add(norm);
                        stack.Push((sub, norm));
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ImportAutoSorter] フォルダ走査中にエラーが発生しました: {ex.Message}");
                return false;
            }
        }

        // インポート前の時点でマテリアル・テクスチャのみで構成されている未整理フォルダ（1〜2階層目）を事前確定する
        private static List<string> SnapshotMaterialOnlyCandidateFolders(List<string> existingFolders, SorterSettingsData settings)
        {
            var result = new List<string>();
            var configuredTargets = GetConfiguredTargetRoots(settings);
            int checkedCount = 0;
            const int MaxCandidateChecks = 100;
            foreach (var folder in existingFolders)
            {
                var parts = folder.Split('/');
                if (parts.Length != 2 && parts.Length != 3) continue;
                var leaf = parts[parts.Length - 1];
                if (ImportAutoSorterClassifier.GenericFolderNames.Contains(leaf)) continue;
                if (IsProtectedRoot(folder)) continue;
                if (IsRelatedToPaths(folder, settings.excludedFolders)) continue;
                if (IsRelatedToPaths(folder, configuredTargets)) continue;
                // 1階層目のフォルダ直下に個別商品とみられる非汎用サブフォルダがある場合はショップ親フォルダとみなし除外する
                if (parts.Length == 2 && ImportAutoSorterClassifier.HasNonGenericSubdirectory(folder)) continue;

                if (++checkedCount > MaxCandidateChecks) break;
                if (ImportAutoSorterClassifier.IsMaterialOrTextureOnlyFolder(folder))
                    result.Add(folder);
            }
            return result;
        }

        private static List<string> GetConfiguredTargetRoots(SorterSettingsData settings)
        {
            if (settings == null || settings.rules == null) return new List<string>();
            return settings.rules
                .Where(r => !string.IsNullOrEmpty(r.targetFolder))
                .Select(r => NormalizeAssetPath(r.targetFolder))
                .Where(p => !string.IsNullOrEmpty(p) && !p.Equals("Assets", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        internal static bool IsSameOrUnder(string path, string root)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
            return path.Equals(root, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Overlaps(string a, string b) =>
            IsSameOrUnder(a, b) || IsSameOrUnder(b, a);

        // folder が対象パスの配下、または対象パスを内包する親フォルダ（双方向包含）に該当するか判定する
        private static bool IsRelatedToPaths(string folder, List<string> targets)
        {
            if (targets == null || targets.Count == 0 || string.IsNullOrEmpty(folder)) return false;
            var normFolder = NormalizeAssetPath(folder);
            foreach (var raw in targets)
            {
                var t = NormalizeAssetPath(raw);
                if (string.IsNullOrEmpty(t) || t.Equals("Assets", StringComparison.OrdinalIgnoreCase)) continue;
                if (Overlaps(normFolder, t)) return true;
            }
            return false;
        }

        internal static void RecordImportedAssets(string[] importedAssets)
        {
            if (!ImportAutoSorterSettings.Data.enabled) return;
            if (!SessionState.GetBool(KeyActive, false) || importedAssets == null || importedAssets.Length == 0) return;
            foreach (var p in importedAssets)
            {
                if (string.IsNullOrEmpty(p)) continue;
                var norm = p.Replace('\\', '/');
                if (norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) && importedBuffer.Add(norm))
                    importedBufferDirty = true;
            }
        }

        private static void FlushImportedBuffer()
        {
            if (!importedBufferDirty || importedBuffer.Count == 0) return;
            if (!SessionState.GetBool(KeyActive, false))
            {
                importedBuffer.Clear();
                importedBufferDirty = false;
                return;
            }
            var list = DeserializeList(SessionState.GetString(KeyImported, ""));
            var set = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
            foreach (var p in importedBuffer) set.Add(p);
            SessionState.SetString(KeyImported, SerializeList(set.ToList()));
            importedBuffer.Clear();
            importedBufferDirty = false;
        }

        private static void OnImportCancelled(string packageName) => ClearSession();
        private static void OnImportFailed(string packageName, string errorMessage) => ClearSession();

        private static void OnImportCompleted(string packageName)
        {
            if (!SessionState.GetBool(KeyActive, false)) return;
            FlushImportedBuffer();
            if (!string.IsNullOrEmpty(packageName))
                SessionState.SetString(KeyPackage, packageName);
            // 完了したインポートは、作業中の状態(KeyActive等)とは別の待ち行列に移す。次のインポートが始まる時のClearSessionで、
            // まだ確認画面を出していない前のパッケージ(コンパイルの完了待ち等)を消していた(2026-12-16)
            EnqueueCompleted(new CompletedImport
            {
                package = SessionState.GetString(KeyPackage, ""),
                preFolders = DeserializeList(SessionState.GetString(KeyPreFolders, "")),
                preRootFiles = DeserializeList(SessionState.GetString(KeyPreRootFiles, "")),
                preMatFolders = DeserializeList(SessionState.GetString(KeyPreMatFolders, "")),
                imported = DeserializeList(SessionState.GetString(KeyImported, "")),
            });
            ClearSession();
            ScheduleProcessCompletedImport();
        }

        private const string KeyCompletedQueue = "ImportAutoSorter.CompletedQueue";

        [Serializable]
        private class CompletedImport
        {
            public string package = "";
            public List<string> preFolders = new List<string>();
            public List<string> preRootFiles = new List<string>();
            public List<string> preMatFolders = new List<string>();
            public List<string> imported = new List<string>();
        }

        [Serializable]
        private class CompletedQueue
        {
            public List<CompletedImport> items = new List<CompletedImport>();
        }

        private static CompletedQueue LoadQueue()
        {
            var json = SessionState.GetString(KeyCompletedQueue, "");
            if (string.IsNullOrEmpty(json)) return new CompletedQueue();
            try { return JsonUtility.FromJson<CompletedQueue>(json) ?? new CompletedQueue(); }
            catch (ArgumentException) { return new CompletedQueue(); }
        }

        private static void SaveQueue(CompletedQueue q) =>
            SessionState.SetString(KeyCompletedQueue, q.items.Count == 0 ? "" : JsonUtility.ToJson(q));

        private static void EnqueueCompleted(CompletedImport item)
        {
            var q = LoadQueue();
            q.items.Add(item);
            SaveQueue(q);
        }

        private static void ScheduleProcessCompletedImport()
        {
            EditorApplication.delayCall -= ProcessCompletedImportFromSession;
            EditorApplication.delayCall += ProcessCompletedImportFromSession;
        }

        private static void ProcessCompletedImportFromSession()
        {
            // 前の版の「完了待ち」(作業中のキーに残っている物)は、待ち行列へ移してから扱う
            if (SessionState.GetBool(KeyPendingComplete, false))
            {
                SessionState.SetBool(KeyPendingComplete, false);
                EnqueueCompleted(new CompletedImport
                {
                    package = SessionState.GetString(KeyPackage, ""),
                    preFolders = DeserializeList(SessionState.GetString(KeyPreFolders, "")),
                    preRootFiles = DeserializeList(SessionState.GetString(KeyPreRootFiles, "")),
                    preMatFolders = DeserializeList(SessionState.GetString(KeyPreMatFolders, "")),
                    imported = DeserializeList(SessionState.GetString(KeyImported, "")),
                });
                ClearSession();
            }
            var q = LoadQueue();
            if (q.items.Count == 0) return;
            // 非同期コンパイルやアセット更新の完了を待ってから確認画面を開く（直後のドメインリロードによる消滅を防ぐ）
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                ScheduleProcessCompletedImport();
                return;
            }
            var item = q.items[0];
            q.items.RemoveAt(0);
            SaveQueue(q);
            if (q.items.Count > 0) ScheduleProcessCompletedImport(); // 残りは次の更新で1つずつ

            var preFolders = new HashSet<string>(item.preFolders ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var preRootFiles = new HashSet<string>(item.preRootFiles ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var preMatFolders = new HashSet<string>(item.preMatFolders ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var imported = (item.imported ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (!ImportAutoSorterSettings.Data.enabled || imported.Count == 0) return;
            ProcessCompletedImport(item.package ?? "", preFolders, preRootFiles, preMatFolders, imported);
        }

        // 作業中のインポートの状態だけを消す(完了したインポートの待ち行列 KeyCompletedQueue は消さない)
        private static void ClearSession()
        {
            importedBuffer.Clear();
            importedBufferDirty = false;
            SessionState.SetBool(KeyActive, false);
            SessionState.SetString(KeyPackage, "");
            SessionState.SetString(KeyPreFolders, "");
            SessionState.SetString(KeyPreRootFiles, "");
            SessionState.SetString(KeyPreMatFolders, "");
            SessionState.SetString(KeyImported, "");
        }

        private static void ProcessCompletedImport(string packageName, HashSet<string> preFolders, HashSet<string> preRootFiles, HashSet<string> preMatFolders, List<string> imported)
        {
            var settings = ImportAutoSorterSettings.Data;
            var configuredTargets = GetConfiguredTargetRoots(settings);

            var filtered = imported.Where(p => !IsExcluded(p, settings.excludedFolders)).ToList();
            if (filtered.Count == 0) return;

            var moveTargets = ExtractTopLevelNewTargets(filtered, preFolders, preRootFiles, settings.excludedFolders, configuredTargets, out int updatedCount);
            bool promotedPriorMaterial = TryPromotePriorMaterialOnlyFolders(filtered, preMatFolders, moveTargets, settings);

            if (moveTargets.Count == 0) return;
            if (!promotedPriorMaterial && settings.skipOnUpdateImport && updatedCount > filtered.Count / 2 && !moveTargets.Any(AssetDatabase.IsValidFolder)) return;

            // ジャンル判定は移動対象となる非除外パスで行い、除外フォルダ内にスクリプト/シェーダーがある場合のみ別途警告を添える
            var classification = ImportAutoSorterClassifier.Classify(filtered, packageName);
            bool excludedHasScriptsOrShaders = imported.Any(p => IsExcluded(p, settings.excludedFolders) && IsScriptOrShaderFile(p));
            if (excludedHasScriptsOrShaders)
            {
                const string warn = "除外フォルダ（Editor / Plugins 等）にもスクリプトまたはシェーダーが同梱されています（これらは元の場所に残ります）。";
                if (!classification.warnings.Contains(warn)) classification.warnings.Add(warn);
            }

            // 設定でオフのジャンルと判定した場合は確認画面を出さず、元の場所に残す（対応する本体フォルダへの合流は除く）
            if (!ImportAutoSorterSettings.GetRule(classification.genre).enabled && string.IsNullOrEmpty(classification.matchedBodyFolder))
            {
                Debug.Log($"[ImportAutoSorter] 「{packageName}」を「{ImportAutoSorterSettings.GenreLabel(classification.genre)}」と判定しました。このジャンルは設定でオフのため振り分けません。");
                return;
            }
            ImportAutoSorterWindow.ShowForImport(packageName, moveTargets, filtered, classification);
        }

        private static bool IsScriptOrShaderFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".cs" || ext == ".dll" || ext == ".asmdef" || ext == ".asmref"
                || ext == ".shader" || ext == ".hlsl" || ext == ".cginc" || ext == ".shadergraph";
        }

        // インポート前からマテリアル・テクスチャのみだった未整理フォルダへ、今回初めて3Dモデル本体が追加された場合、
        // 先行マテリアルごと移動できるよう該当フォルダを移動対象へ昇格する（候補フォルダ自身に3Dモデルが追加された場合のみ）
        private static bool TryPromotePriorMaterialOnlyFolders(List<string> filtered, HashSet<string> preMatFolders, List<string> moveTargets, SorterSettingsData settings)
        {
            if (preMatFolders == null || preMatFolders.Count == 0) return false;

            var configuredTargets = GetConfiguredTargetRoots(settings);
            var promoted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in filtered)
            {
                string ext = Path.GetExtension(p).ToLowerInvariant();
                if (ext != ".prefab" && ext != ".fbx" && ext != ".obj" && ext != ".blend") continue;

                var parts = p.Split('/');
                if (parts.Length < 3) continue;

                // 2階層構造（ショップ名/商品名/...）の場合は商品フォルダ(top2)のみを対象とし、親(top1)へのフォールバックによる誤昇格を防ぐ
                string candidate = null;
                if (parts.Length >= 4 && !ImportAutoSorterClassifier.GenericFolderNames.Contains(parts[2]))
                {
                    string top2 = parts[0] + "/" + parts[1] + "/" + parts[2];
                    if (preMatFolders.Contains(top2)) candidate = top2;
                }
                else if (!ImportAutoSorterClassifier.GenericFolderNames.Contains(parts[1]))
                {
                    string top1 = parts[0] + "/" + parts[1];
                    if (preMatFolders.Contains(top1)) candidate = top1;
                }

                if (candidate == null) continue;
                if (!AssetDatabase.IsValidFolder(candidate) || IsProtectedRoot(candidate)) continue;
                if (IsRelatedToPaths(candidate, settings.excludedFolders) || IsRelatedToPaths(candidate, configuredTargets)) continue;

                promoted.Add(candidate);
            }

            if (promoted.Count == 0) return false;

            foreach (var pf in promoted)
            {
                if (!moveTargets.Contains(pf, StringComparer.OrdinalIgnoreCase))
                    moveTargets.Add(pf);
            }

            // 昇格した親フォルダ配下の個別ターゲットを重複除去して整理する
            var ordered = moveTargets.OrderBy(p => p.Length).ToList();
            moveTargets.Clear();
            foreach (var t in ordered)
            {
                if (!moveTargets.Any(parent => t.Equals(parent, StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    moveTargets.Add(t);
                }
            }
            return true;
        }

        /// <summary>
        /// 既存フォルダや除外フォルダ・設定ルートを巻き込まないよう、今回新規に作られた最上位フォルダ、またはAssets直下に増えた新規ファイルを抽出する。
        /// </summary>
        internal static List<string> ExtractTopLevelNewTargets(List<string> imported, HashSet<string> preFolders, HashSet<string> preRootFiles, List<string> excludedFolders, List<string> configuredTargets, out int inExistingFolderCount)
        {
            inExistingFolderCount = 0;
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // ループ内の繰り返し正規化・syscall を避けるため、事前正規化とメモ化を行う
            var normExcluded = (excludedFolders ?? new List<string>())
                .Select(NormalizeAssetPath)
                .Where(p => !string.IsNullOrEmpty(p) && !p.Equals("Assets", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var normConfigured = (configuredTargets ?? new List<string>())
                .Select(NormalizeAssetPath)
                .Where(p => !string.IsNullOrEmpty(p) && !p.Equals("Assets", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var reparseCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            bool IsSegmentReparseCached(string segPath)
            {
                if (reparseCache.TryGetValue(segPath, out var cached)) return cached;
                bool val = (Directory.Exists(segPath) || File.Exists(segPath)) && IsReparsePoint(segPath);
                reparseCache[segPath] = val;
                return val;
            }

            bool HasReparseCached(string fullPath)
            {
                var parts = fullPath.Split('/');
                string cur = parts[0];
                for (int i = 1; i < parts.Length; i++)
                {
                    cur = cur + "/" + parts[i];
                    if (IsSegmentReparseCached(cur)) return true;
                }
                return false;
            }

            bool OverlapsAny(string folder, List<string> list)
            {
                for (int i = 0; i < list.Count; i++)
                    if (Overlaps(folder, list[i])) return true;
                return false;
            }

            foreach (var path in imported)
            {
                if (IsProtectedRoot(path) || HasReparseCached(path)) continue;

                var parts = path.Split('/');
                string foundNewFolder = null;
                string cur = parts[0];
                for (int i = 1; i < parts.Length - 1; i++)
                {
                    cur = cur + "/" + parts[i];
                    if (IsProtectedRoot(cur) || IsSegmentReparseCached(cur)) { foundNewFolder = null; break; }
                    // 除外フォルダや設定ルートを内包する親フォルダは移動対象にせず、より深い非除外サブフォルダへ降りる
                    if (OverlapsAny(cur, normExcluded) || OverlapsAny(cur, normConfigured))
                        continue;
                    if (!preFolders.Contains(cur) && AssetDatabase.IsValidFolder(cur))
                    {
                        foundNewFolder = cur;
                        break;
                    }
                }

                if (foundNewFolder != null)
                {
                    targets.Add(foundNewFolder);
                }
                else if (AssetDatabase.IsValidFolder(path))
                {
                    if (!preFolders.Contains(path) && !OverlapsAny(path, normExcluded) && !OverlapsAny(path, normConfigured))
                        targets.Add(path);
                }
                else
                {
                    var parent = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "Assets";
                    if (parent.Equals("Assets", StringComparison.OrdinalIgnoreCase) && !preRootFiles.Contains(path))
                        targets.Add(path);
                    else
                        inExistingFolderCount++;
                }
            }

            var list = targets.OrderBy(p => p.Length).ToList();
            var dedup = new List<string>();
            foreach (var t in list)
            {
                if (!dedup.Any(parent => t.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase)))
                    dedup.Add(t);
            }
            return dedup;
        }

        internal static bool IsProtectedRoot(string path) =>
            ProtectedRootFolders.Any(pf => IsSameOrUnder(path, pf));

        private static bool IsExcluded(string path, List<string> excluded)
        {
            if (excluded == null || excluded.Count == 0 || string.IsNullOrEmpty(path)) return false;
            var normPath = NormalizeAssetPath(path);
            foreach (var raw in excluded)
            {
                var ex = NormalizeAssetPath(raw);
                if (!string.IsNullOrEmpty(ex) && IsSameOrUnder(normPath, ex))
                    return true;
            }
            return false;
        }

        private static readonly char[] InvalidSegmentChars = { ':', '*', '?', '"', '<', '>', '|' };

        internal static bool IsValidAssetsFolderPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var norm = NormalizeAssetPath(path);
            if (!norm.Equals("Assets", StringComparison.OrdinalIgnoreCase) && !norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                return false;
            if (norm.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || norm.IndexOfAny(InvalidSegmentChars) >= 0)
                return false;
            if (norm.Split('/').Any(seg => string.IsNullOrEmpty(seg) || seg == ".." || seg == ".")) return false;
            return true;
        }

        internal static string NormalizeAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            var s = path.Replace('\\', '/').Trim();
            while (s.Contains("//")) s = s.Replace("//", "/");
            return s.TrimEnd('/');
        }

        // ---------- 安全な移動と元に戻す ----------

        internal static bool HasLastMove => SessionState.GetInt(KeyLastMovesCount, 0) > 0;

        internal static bool MoveTargets(
            List<string> sources,
            string targetFolder,
            bool wrapLooseFiles,
            string packageName,
            out string errorSummary,
            bool mergeIntoExisting = false,
            string priorMaterialFolder = null,
            string priorMaterialRel = null,
            string matchedBodyFolder = null,
            string matchedBodyRoot = null,
            string matchedBodyRel = null)
        {
            errorSummary = "";
            if (sources == null || sources.Count == 0 || string.IsNullOrEmpty(targetFolder)) return false;

            targetFolder = NormalizeAssetPath(targetFolder);
            if (!IsValidAssetsFolderPath(targetFolder))
            {
                errorSummary = "移動先は Assets 配下の有効なフォルダを指定してください。";
                return false;
            }
            if (IsProtectedRoot(targetFolder))
            {
                errorSummary = $"Unity の特殊フォルダ（{targetFolder}）へは移動できません。別のフォルダを指定してください。";
                return false;
            }
            if (HasReparsePointInPath(targetFolder))
            {
                errorSummary = $"シンボリックリンク・ジャンクションを含むパス（{targetFolder}）へは移動できません。";
                return false;
            }

            // 移動元と移動先の安全検証（特殊フォルダ・設定ルート親フォルダ・除外フォルダ関連・リパースポイント・親子包含を防ぐ）
            var settingsData = ImportAutoSorterSettings.Data;
            var configuredTargets = GetConfiguredTargetRoots(settingsData);
            var excludedFolders = settingsData.excludedFolders ?? new List<string>();
            foreach (var src in sources)
            {
                var normSrc = NormalizeAssetPath(src);
                if (!IsValidAssetsFolderPath(normSrc))
                {
                    errorSummary = $"不正な移動元パス（{normSrc}）は移動できません。";
                    return false;
                }
                if (normSrc.Equals("Assets", StringComparison.OrdinalIgnoreCase) || IsProtectedRoot(normSrc))
                {
                    errorSummary = $"保護対象のフォルダ（{normSrc}）は移動できません。";
                    return false;
                }
                if (HasReparsePointInPath(normSrc))
                {
                    errorSummary = $"シンボリックリンク・ジャンクションを含むパス（{normSrc}）は安全のため移動できません。";
                    return false;
                }
                if (configuredTargets.Any(t => t.Equals(normSrc, StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith(normSrc + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    errorSummary = $"振り分け先として設定されているフォルダまたはその親フォルダ（{normSrc}）は移動できません。";
                    return false;
                }
                if (IsRelatedToPaths(normSrc, excludedFolders))
                {
                    errorSummary = $"除外フォルダまたはその関連フォルダ（{normSrc}）は移動できません。";
                    return false;
                }
                if (targetFolder.Equals(normSrc, StringComparison.OrdinalIgnoreCase)
                    || targetFolder.StartsWith(normSrc + "/", StringComparison.OrdinalIgnoreCase))
                {
                    errorSummary = $"移動先（{targetFolder}）が移動元（{normSrc}）の内側になっているため移動できません。";
                    return false;
                }
            }

            // 移す物が1つも無ければ、フォルダを作る前に止める。作ったフォルダは覚えておき、1件も移せなかった時に片付ける
            // (以前は先に作り、0件・全件失敗の時に空のフォルダが残った。2026-12-16)
            if (!sources.Any(s => AssetDatabase.IsValidFolder(NormalizeAssetPath(s)) || File.Exists(NormalizeAssetPath(s))))
            {
                errorSummary = "移動対象が見つかりませんでした（すでに移動または削除されている可能性があります）。";
                return false;
            }
            var createdFolders = new List<string>();
            string firstMissing = FirstMissingFolder(targetFolder);
            EnsureFolder(targetFolder);
            if (!AssetDatabase.IsValidFolder(targetFolder))
            {
                errorSummary = $"移動先フォルダ（{targetFolder}）を作成できませんでした。";
                return false;
            }
            if (firstMissing != null) createdFolders.Add(firstMissing);

            string destParent = targetFolder;
            bool hasLooseFiles = sources.Any(s => !AssetDatabase.IsValidFolder(s));
            if (wrapLooseFiles && hasLooseFiles && sources.Count > 1 && !mergeIntoExisting)
            {
                string safeName = SanitizeFolderName(packageName);
                string wrapped = AssetDatabase.GenerateUniqueAssetPath($"{targetFolder}/{safeName}");
                if (string.IsNullOrEmpty(AssetDatabase.CreateFolder(targetFolder, Path.GetFileName(wrapped))))
                {
                    errorSummary = $"まとめフォルダ（{wrapped}）を作成できませんでした。";
                    DeleteCreatedFoldersIfEmpty(createdFolders);
                    return false;
                }
                createdFolders.Add(wrapped);
                destParent = wrapped;
            }

            string normMatchedBody = NormalizeAssetPath(matchedBodyFolder);
            string normMatchedRoot = NormalizeAssetPath(matchedBodyRoot);
            string normMatchedRel = NormalizeAssetPath(matchedBodyRel);
            string matchedRelFirst = !string.IsNullOrEmpty(normMatchedRel) ? normMatchedRel.Split('/')[0] : "";

            var movedPairs = new List<string>();
            var errors = new List<string>();
            var emptyFoldersToClean = new List<string>();
            var reservedDest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folderDestMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int alreadyAtDestCount = 0;

            try
            {
                AssetDatabase.StartAssetEditing();
                try
                {
                    foreach (var src in sources)
                    {
                        var normSrc = NormalizeAssetPath(src);
                        bool srcIsFolder = AssetDatabase.IsValidFolder(normSrc);
                        if (!srcIsFolder && string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(normSrc))) continue;

                        // 本体フォルダへの合流時、ルーズファイルや兄弟フォルダ混在で destParent == matchedBodyFolder の場合でも
                        // ソース単位で合流先を合わせて二重入れ子を防ぐ
                        if (mergeIntoExisting && srcIsFolder && !string.IsNullOrEmpty(normMatchedBody)
                            && destParent.Equals(normMatchedBody, StringComparison.OrdinalIgnoreCase))
                        {
                            string alignedMergeDest = null;
                            if (!string.IsNullOrEmpty(normMatchedRel) && normSrc.Equals("Assets/" + normMatchedRel, StringComparison.OrdinalIgnoreCase))
                                alignedMergeDest = normMatchedBody;
                            else if (!string.IsNullOrEmpty(normMatchedRoot) && !string.IsNullOrEmpty(matchedRelFirst)
                                && normSrc.Equals("Assets/" + matchedRelFirst, StringComparison.OrdinalIgnoreCase)
                                && AssetDatabase.IsValidFolder($"{normMatchedRoot}/{matchedRelFirst}"))
                                alignedMergeDest = $"{normMatchedRoot}/{matchedRelFirst}";

                            if (!string.IsNullOrEmpty(alignedMergeDest) && !normSrc.Equals(alignedMergeDest, StringComparison.OrdinalIgnoreCase))
                            {
                                if (HasReparsePointInPath(alignedMergeDest))
                                {
                                    errors.Add($"{alignedMergeDest} はシンボリックリンク・ジャンクションを含むためマージ先にできません。");
                                    continue;
                                }
                                MoveFolderContentsMerge(normSrc, alignedMergeDest, movedPairs, errors, emptyFoldersToClean, reservedDest);
                                folderDestMap[normSrc] = alignedMergeDest;
                                continue;
                            }
                        }

                        string leaf = Path.GetFileName(normSrc);
                        string desired = $"{destParent}/{leaf}";
                        if (string.Equals(normSrc, desired, StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyAtDestCount++;
                            if (srcIsFolder) folderDestMap[normSrc] = desired;
                            continue;
                        }

                        if (mergeIntoExisting && srcIsFolder && (AssetDatabase.IsValidFolder(desired) || Directory.Exists(desired)))
                        {
                            if (HasReparsePointInPath(desired))
                            {
                                errors.Add($"{desired} はシンボリックリンク・ジャンクションを含むためマージ先にできません。");
                                continue;
                            }
                            MoveFolderContentsMerge(normSrc, desired, movedPairs, errors, emptyFoldersToClean, reservedDest);
                            folderDestMap[normSrc] = desired;
                        }
                        else
                        {
                            string dst = ReserveUniquePath(desired, reservedDest, srcIsFolder);
                            string srcGuid = AssetDatabase.AssetPathToGUID(normSrc);
                            var err = AssetDatabase.MoveAsset(normSrc, dst);
                            if (string.IsNullOrEmpty(err))
                            {
                                movedPairs.Add(MoveRecord(normSrc, dst, srcGuid));
                                if (srcIsFolder) folderDestMap[normSrc] = dst;
                            }
                            else
                            {
                                errors.Add($"{normSrc} → {dst}: {err}");
                            }
                        }
                    }
                }
                finally
                {
                    AssetDatabase.StopAssetEditing();
                    AssetDatabase.Refresh();
                }

                // 第1フェーズが1件でも失敗した場合は第2フェーズ（先行マテリアル合流）を実行しない。
                // 以前は1件でも移せたら進み、本体だけ元の場所・マテリアルだけ移動先に分かれていた(2026-12-16)
                bool phase1Succeeded = errors.Count == 0 && (movedPairs.Count > 0 || alreadyAtDestCount > 0);
                if (phase1Succeeded && !string.IsNullOrEmpty(priorMaterialFolder))
                {
                    var normPrior = NormalizeAssetPath(priorMaterialFolder);
                    bool priorOverlapsSource = sources.Any(s =>
                    {
                        var ns = NormalizeAssetPath(s);
                        return normPrior.Equals(ns, StringComparison.OrdinalIgnoreCase)
                            || normPrior.StartsWith(ns + "/", StringComparison.OrdinalIgnoreCase)
                            || ns.StartsWith(normPrior + "/", StringComparison.OrdinalIgnoreCase);
                    });
                    bool priorIsConfigRootOrParent = configuredTargets.Any(t =>
                        t.Equals(normPrior, StringComparison.OrdinalIgnoreCase)
                        || t.StartsWith(normPrior + "/", StringComparison.OrdinalIgnoreCase));

                    if (!priorOverlapsSource && !priorIsConfigRootOrParent && !IsRelatedToPaths(normPrior, excludedFolders)
                        && !HasReparsePointInPath(normPrior)
                        && IsValidAssetsFolderPath(normPrior) && !normPrior.Equals("Assets", StringComparison.OrdinalIgnoreCase)
                        && !IsProtectedRoot(normPrior) && AssetDatabase.IsValidFolder(normPrior))
                    {
                        string priorDest = ResolvePriorMaterialDest(destParent, priorMaterialRel, normPrior, folderDestMap);
                        bool invalidRelation = string.IsNullOrEmpty(priorDest)
                            || !IsValidAssetsFolderPath(priorDest)
                            || priorDest.Equals("Assets", StringComparison.OrdinalIgnoreCase)
                            || IsProtectedRoot(priorDest)
                            || IsRelatedToPaths(priorDest, excludedFolders)
                            || HasReparsePointInPath(priorDest)
                            || priorDest.Equals(normPrior, StringComparison.OrdinalIgnoreCase)
                            || priorDest.StartsWith(normPrior + "/", StringComparison.OrdinalIgnoreCase)
                            || normPrior.StartsWith(priorDest + "/", StringComparison.OrdinalIgnoreCase);
                        if (!invalidRelation)
                        {
                            if (!AssetDatabase.IsValidFolder(priorDest))
                            {
                                string parentOfPriorDest = Path.GetDirectoryName(priorDest)?.Replace('\\', '/');
                                if (!string.IsNullOrEmpty(parentOfPriorDest) && IsValidAssetsFolderPath(parentOfPriorDest))
                                    EnsureFolder(parentOfPriorDest);
                            }

                            var priorReserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            AssetDatabase.StartAssetEditing();
                            try
                            {
                                if (AssetDatabase.IsValidFolder(priorDest) || Directory.Exists(priorDest))
                                {
                                    // 先に入れていたマテリアルのフォルダは今回のインポートより前から有る物なので、空になっても消さない
                                    // (フォルダのGUIDを残す。2026-12-16)。空のフォルダのリストは捨てる
                                    MoveFolderContentsMerge(normPrior, priorDest, movedPairs, errors, new List<string>(), priorReserved);
                                }
                                else
                                {
                                    string priorGuid = AssetDatabase.AssetPathToGUID(normPrior);
                                    var err = AssetDatabase.MoveAsset(normPrior, priorDest);
                                    if (string.IsNullOrEmpty(err)) movedPairs.Add(MoveRecord(normPrior, priorDest, priorGuid));
                                    else errors.Add($"{normPrior} → {priorDest}: {err}");
                                }
                            }
                            finally
                            {
                                AssetDatabase.StopAssetEditing();
                                AssetDatabase.Refresh();
                            }
                        }
                    }
                }

                // マージ移動後に完全に空になった元フォルダだけを一括掃除する(非管理ファイルが残っていれば消さない)
                if (emptyFoldersToClean.Count > 0)
                {
                    AssetDatabase.StartAssetEditing();
                    try
                    {
                        foreach (var dir in emptyFoldersToClean.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(d => d.Length))
                        {
                            if (IsProtectedRoot(dir) || dir.Equals("Assets", StringComparison.OrdinalIgnoreCase)) continue;
                            if (configuredTargets.Any(t => t.Equals(dir, StringComparison.OrdinalIgnoreCase) || t.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase))) continue;
                            try
                            {
                                if (AssetDatabase.IsValidFolder(dir) && Directory.Exists(dir)
                                    && Directory.GetFiles(dir).All(f => f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                                    && Directory.GetDirectories(dir).Length == 0)
                                {
                                    if (!AssetDatabase.DeleteAsset(dir)) errors.Add($"空フォルダ削除失敗 ({dir})");
                                }
                            }
                            catch (Exception ex)
                            {
                                errors.Add($"空フォルダ削除失敗 ({dir}): {ex.Message}");
                            }
                        }
                    }
                    finally
                    {
                        AssetDatabase.StopAssetEditing();
                        AssetDatabase.Refresh();
                    }
                }
            }
            finally
            {
                if (movedPairs.Count > 0)
                {
                    SessionState.SetString(KeyLastMoves, SerializeList(movedPairs));
                    SessionState.SetInt(KeyLastMovesCount, movedPairs.Count);
                    Debug.Log($"[ImportAutoSorter] {movedPairs.Count}件を {destParent} へ移動しました。");
                }
            }

            // 1件も移せなかった時は、この処理で作ったフォルダ(中が空の物)だけを片付ける
            if (movedPairs.Count == 0) DeleteCreatedFoldersIfEmpty(createdFolders);

            if (errors.Count > 0)
            {
                errorSummary = string.Join("\n", errors);
                Debug.LogWarning($"[ImportAutoSorter] 一部の移動に失敗しました:\n{errorSummary}");
            }
            else if (movedPairs.Count == 0 && alreadyAtDestCount > 0)
            {
                errorSummary = "移動対象はすでに指定フォルダ内にあるため、移動は不要です。";
            }
            else if (movedPairs.Count == 0)
            {
                errorSummary = "移動対象が見つかりませんでした（すでに移動または削除されている可能性があります）。";
            }
            return movedPairs.Count > 0;
        }

        private static string ResolvePriorMaterialDest(string destParent, string priorMaterialRel, string normPrior, Dictionary<string, string> folderDestMap)
        {
            string rel = NormalizeAssetPath(priorMaterialRel);
            if (string.IsNullOrEmpty(rel))
                rel = Path.GetFileName(normPrior);

            // 移動元のフルパスが Assets/<rel> と一致する場合（2階層目のみ移動した場合等）はその実際の移動先を直接使う
            string fullSrcCandidate = "Assets/" + rel;
            if (folderDestMap.TryGetValue(fullSrcCandidate, out var exactDst))
                return exactDst;

            // 先頭フォルダ（Assets/<segs[0]>）が移動された場合は、その実際の移動先を起点に残りパスを繋ぐ
            var segs = rel.Split('/');
            if (segs.Length > 0 && folderDestMap.TryGetValue("Assets/" + segs[0], out var actualRoot))
            {
                if (segs.Length == 1) return actualRoot;
                return actualRoot + "/" + string.Join("/", segs.Skip(1));
            }
            return $"{destParent}/{rel}";
        }

        private static string ReserveUniquePath(string desired, HashSet<string> reserved, bool isFolder = false)
        {
            string candidate = AssetDatabase.GenerateUniqueAssetPath(desired);
            if (!reserved.Contains(candidate) && !Directory.Exists(candidate) && !File.Exists(candidate))
            {
                reserved.Add(candidate);
                return candidate;
            }
            string dir = Path.GetDirectoryName(desired)?.Replace('\\', '/') ?? "Assets";
            string stem = isFolder ? Path.GetFileName(desired) : Path.GetFileNameWithoutExtension(desired);
            string ext = isFolder ? "" : Path.GetExtension(desired);
            for (int i = 1; i <= 200; i++)
            {
                candidate = $"{dir}/{stem} {i}{ext}";
                if (!reserved.Contains(candidate) && !Directory.Exists(candidate) && !File.Exists(candidate)
                    && !AssetDatabase.IsValidFolder(candidate) && string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(candidate)))
                {
                    reserved.Add(candidate);
                    return candidate;
                }
            }
            reserved.Add(desired);
            return desired;
        }

        internal static bool IsUnityIgnoredEntry(string leafName) =>
            string.IsNullOrEmpty(leafName) || leafName.StartsWith(".") || leafName.EndsWith("~");

        internal static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }

        // パス自身および Assets 配下のすべての先祖ディレクトリにリパースポイントが含まれるか判定する
        internal static bool HasReparsePointInPath(string path)
        {
            var norm = NormalizeAssetPath(path);
            if (string.IsNullOrEmpty(norm)) return false;
            var parts = norm.Split('/');
            string cur = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                cur = cur + "/" + parts[i];
                if ((Directory.Exists(cur) || File.Exists(cur)) && IsReparsePoint(cur))
                    return true;
            }
            return false;
        }

        private static void MoveFolderContentsMerge(string srcFolder, string dstFolder, List<string> movedPairs, List<string> errors, List<string> emptyFolders, HashSet<string> reservedDest)
        {
            if (!Directory.Exists(srcFolder) || IsReparsePoint(srcFolder)) return;
            if (Directory.Exists(dstFolder) && IsReparsePoint(dstFolder))
            {
                errors.Add($"{dstFolder} はシンボリックリンク・ジャンクションのためマージ先にできません。");
                return;
            }

            string[] subDirs;
            string[] files;
            try
            {
                subDirs = Directory.GetDirectories(srcFolder);
                files = Directory.GetFiles(srcFolder);
            }
            catch (Exception ex)
            {
                errors.Add($"{srcFolder} の読み取り失敗: {ex.Message}");
                return;
            }

            foreach (var subDir in subDirs)
            {
                var normSub = subDir.Replace('\\', '/');
                var leaf = Path.GetFileName(normSub);
                if (IsUnityIgnoredEntry(leaf) || IsReparsePoint(subDir)) continue;
                var targetSub = $"{dstFolder}/{leaf}";
                if (Directory.Exists(targetSub) && IsReparsePoint(targetSub))
                {
                    errors.Add($"{targetSub} はシンボリックリンク・ジャンクションのためマージ先にできません。");
                    continue;
                }
                if (AssetDatabase.IsValidFolder(targetSub) || Directory.Exists(targetSub) || reservedDest.Contains(targetSub))
                {
                    MoveFolderContentsMerge(normSub, targetSub, movedPairs, errors, emptyFolders, reservedDest);
                }
                else
                {
                    string subGuid = AssetDatabase.AssetPathToGUID(normSub);
                    var err = AssetDatabase.MoveAsset(normSub, targetSub);
                    if (string.IsNullOrEmpty(err))
                    {
                        reservedDest.Add(targetSub);
                        movedPairs.Add(MoveRecord(normSub, targetSub, subGuid));
                    }
                    else
                    {
                        errors.Add($"{normSub} → {targetSub}: {err}");
                    }
                }
            }

            foreach (var file in files)
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                var normFile = file.Replace('\\', '/');
                var leaf = Path.GetFileName(normFile);
                if (IsUnityIgnoredEntry(leaf)) continue;
                var targetFile = ReserveUniquePath($"{dstFolder}/{leaf}", reservedDest);
                string fileGuid = AssetDatabase.AssetPathToGUID(normFile);
                var err = AssetDatabase.MoveAsset(normFile, targetFile);
                if (string.IsNullOrEmpty(err)) movedPairs.Add(MoveRecord(normFile, targetFile, fileGuid));
                else errors.Add($"{normFile} → {targetFile}: {err}");
            }

            emptyFolders.Add(srcFolder);
        }

        // path までの途中で、まだ無い一番上のフォルダ(全部あればnull)
        private static string FirstMissingFolder(string path)
        {
            var norm = NormalizeAssetPath(path);
            if (string.IsNullOrEmpty(norm) || AssetDatabase.IsValidFolder(norm)) return null;
            var parts = norm.Split('/');
            string cur = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                cur += "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(cur)) return cur;
            }
            return null;
        }

        // この処理で作ったフォルダを、中が空(.metaだけ・空のサブフォルダだけ)の時に限って消す。新しい物から順に
        private static void DeleteCreatedFoldersIfEmpty(List<string> created)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                var dir = created[i];
                if (!AssetDatabase.IsValidFolder(dir) || !Directory.Exists(dir)) continue;
                bool empty = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).All(f => f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase));
                if (empty && !AssetDatabase.DeleteAsset(dir))
                    Debug.LogWarning($"[ImportAutoSorter] 空フォルダを削除できませんでした（{dir}）");
            }
        }

        // 移動の記録は「移動元\t移動先\t移動した物のGUID」。MoveAssetはGUIDを変えないので、
        // 元に戻す時に移動先の物が同じGUIDかを確かめられる(2026-12-16)
        private static string MoveRecord(string src, string dst, string guid) => $"{src}\t{dst}\t{guid}";

        private static bool TryParseMoveRecord(string line, out string orig, out string moved, out string guid)
        {
            var parts = line.Split('\t');
            orig = parts.Length >= 2 ? parts[0] : null;
            moved = parts.Length >= 2 ? parts[1] : null;
            guid = parts.Length >= 3 ? parts[2] : "";
            return parts.Length == 2 || parts.Length == 3;
        }

        internal static bool UndoLastMove()
        {
            var lines = DeserializeList(SessionState.GetString(KeyLastMoves, ""));
            if (lines.Count == 0)
            {
                SessionState.SetInt(KeyLastMovesCount, 0);
                return false;
            }

            // StartAssetEditing の前に必要な親フォルダをすべて確保しておく
            var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines)
            {
                if (!TryParseMoveRecord(line, out var origPath, out _, out _)) continue;
                string origParent = Path.GetDirectoryName(origPath)?.Replace('\\', '/') ?? "Assets";
                if (IsValidAssetsFolderPath(origParent)) parents.Add(origParent);
            }
            foreach (var p in parents.OrderBy(x => x.Length)) EnsureFolder(p);

            int restored = 0;
            var remaining = new List<string>();
            var errors = new List<string>();
            var failedMovedPaths = new List<string>();

            AssetDatabase.StartAssetEditing();
            try
            {
                // 後から合流したファイルを先に元の場所へ戻すため逆順で処理する
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    var line = lines[i];
                    if (!TryParseMoveRecord(line, out var orig, out var moved, out var guid)) continue;

                    // 移動した物と同じ物か、GUIDで確かめてから戻す。違う物(移動先に別のアセットが置かれた等)や、
                    // GUIDの無い古い形の記録は戻さない。戻せない子があるので、その親フォルダも下で保留になる
                    string nowGuid = AssetDatabase.AssetPathToGUID(moved);
                    if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(nowGuid) || nowGuid != guid)
                    {
                        failedMovedPaths.Add(moved);
                        errors.Add(string.IsNullOrEmpty(guid)
                            ? $"{moved}: 移動時のGUIDが記録されていない古い履歴のため、復元を見送りました。"
                            : string.IsNullOrEmpty(nowGuid)
                                ? $"{moved}: 移動先にアセットが見つからないため復元をスキップしました（すでに移動または削除されている可能性があります）。"
                                : $"{moved}: 移動先に別のアセットが置かれているため復元をスキップしました。");
                        continue;
                    }

                    // 配下の子パスの復元に失敗している親フォルダは、パス整合性を保つため復元を保留する
                    if (failedMovedPaths.Any(fp => fp.StartsWith(moved + "/", StringComparison.OrdinalIgnoreCase)))
                    {
                        remaining.Add(line);
                        failedMovedPaths.Add(moved);
                        errors.Add($"{moved} → {orig}: 配下に復元未完了のファイルが残っているため保留しました。");
                        continue;
                    }

                    var err = AssetDatabase.MoveAsset(moved, orig);
                    if (string.IsNullOrEmpty(err))
                    {
                        restored++;
                    }
                    else
                    {
                        remaining.Add(line);
                        failedMovedPaths.Add(moved);
                        errors.Add($"{moved} → {orig}: {err}");
                        Debug.LogWarning($"[ImportAutoSorter] 元に戻せませんでした（{moved} → {orig}）: {err}");
                    }
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                AssetDatabase.Refresh();
            }
            remaining.Reverse();

            // 失敗分があれば履歴に残し、全件成功時のみ履歴をクリアする
            SessionState.SetString(KeyLastMoves, SerializeList(remaining));
            SessionState.SetInt(KeyLastMovesCount, remaining.Count);
            if (errors.Count > 0)
            {
                EditorUtility.DisplayDialog("Import Auto Sorter", "一部を元に戻せませんでした:\n" + string.Join("\n", errors.Take(10)), "OK");
            }
            else if (restored > 0)
            {
                Debug.Log($"[ImportAutoSorter] 直前の移動を元に戻しました（{restored}件）。");
            }
            return restored > 0;
        }

        internal static void EnsureFolder(string folderPath)
        {
            folderPath = NormalizeAssetPath(folderPath);
            if (AssetDatabase.IsValidFolder(folderPath)) return;
            var parts = folderPath.Split('/');
            string cur = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                if (string.IsNullOrEmpty(parts[i])) continue;
                string next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(cur, parts[i]);
                cur = next;
            }
        }

        private static string SanitizeFolderName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "ImportedPackage";
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Replace('/', '_').Trim().Trim('.');
            return string.IsNullOrEmpty(name) ? "ImportedPackage" : name;
        }

        private static string SerializeList(List<string> list) =>
            JsonUtility.ToJson(new StringListWrapper { items = list ?? new List<string>() });

        private static List<string> DeserializeList(string json)
        {
            if (string.IsNullOrEmpty(json)) return new List<string>();
            try
            {
                var w = JsonUtility.FromJson<StringListWrapper>(json);
                return w?.items ?? new List<string>();
            }
            catch
            {
                return new List<string>();
            }
        }
    }

    internal class ImportAutoSorterPostprocessor : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            ImportAutoSorterWatcher.RecordImportedAssets(importedAssets);
        }
    }
}
