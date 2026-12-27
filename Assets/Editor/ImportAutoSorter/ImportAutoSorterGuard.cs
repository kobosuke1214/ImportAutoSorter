using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace ImportAutoSorter
{
    /// <summary>
    /// unitypackage のインポート画面が開いた際に、共有ライブラリや編集済みファイルのチェックを既定で外して上書きを防ぐ。
    /// </summary>
    [InitializeOnLoad]
    internal static class ImportAutoSorterGuard
    {
        private const string LogPrefix = "[ImportAutoSorter/Guard]";
        private const string EnabledPrefKey = "ImportAutoSorter.Guard.Enabled";
        private const string PendingPackageKey = "ImportAutoSorter.Guard.PendingPkg";
        private const string PendingGuidsKey = "ImportAutoSorter.Guard.PendingGuids";
        // インポート完了後、記録が済むまで保持する（記録前にドメインリロードが起きても再開できるようにする）
        private const string RecordQueueKey = "ImportAutoSorter.Guard.RecordQueue";
        private const string RecordQueuePkgKey = "ImportAutoSorter.Guard.RecordQueuePkg";
        internal const string RecordPath = "UserSettings/ImportAutoSorterGuard.json";
        private const double PollInterval = 0.2;

        // Assets内でも共有ライブラリとして扱う場所と、導入済みかを見分けるVPMパッケージID
        private static readonly (string folder, string[] packageIds)[] SharedFolders =
        {
            ("Assets/lilToon/", new[] { "jp.lilxyzw.liltoon" }),
            ("Assets/_PoiyomiShaders/", new[] { "com.poiyomi.toon" }),
            ("Assets/VRCSDK/", new[] { "com.vrchat.avatars", "com.vrchat.worlds" }),
        };

        // アバターや衣装の.unitypackageによく同梱される共有ライブラリ(パッケージIDの先頭)。
        // VPMを使わず手で入れた人の版は管理の記録に無いので、IDで守る。無いと、同梱の古い版で上書きされて新旧が混ざる(2026-12-27、インポート画面で再現)
        private static readonly string[] SharedPackagePrefixes =
        {
            "com.vrchat.", "jp.lilxyzw.", "com.poiyomi.", "nadena.dev.", "com.anatawa12.", "com.vrcfury.",
        };

        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private const BindingFlags Public = BindingFlags.Instance | BindingFlags.Public;

        private static readonly Type ImportWindowType = typeof(Editor).Assembly.GetType("UnityEditor.PackageImport");
        private static readonly Type ItemType = typeof(Editor).Assembly.GetType("UnityEditor.ImportPackageItem");
        private static readonly FieldInfo ItemsField = ImportWindowType?.GetField("m_ImportPackageItems", Private);
        private static readonly FieldInfo TreeField = ImportWindowType?.GetField("m_Tree", Private);
        private static readonly FieldInfo PackageNameField = ImportWindowType?.GetField("m_PackageName", Private);
        private static readonly FieldInfo GuidField = ItemType?.GetField("guid", Public);
        private static readonly FieldInfo DestinationField = ItemType?.GetField("destinationAssetPath", Public);
        private static readonly FieldInfo ExistingField = ItemType?.GetField("existingAssetPath", Public);
        private static readonly FieldInfo EnabledField = ItemType?.GetField("enabledStatus", Public);
        private static readonly FieldInfo IsFolderField = ItemType?.GetField("isFolder", Public);
        private static readonly FieldInfo ExistsField = ItemType?.GetField("exists", Public);
        private static readonly FieldInfo ChangedField = ItemType?.GetField("assetChanged", Public);

        internal enum Category { New, Unchanged, Updated, Unknown, Edited, Shared }

        internal class Entry
        {
            public object item;
            public string guid;
            public string destination;
            public string existing;
            public Category category;
            public bool hasRecord;

            public bool Enabled
            {
                get => (int)EnabledField.GetValue(item) > 0;
                set => EnabledField.SetValue(item, value ? 1 : 0);
            }
        }

        internal class Session
        {
            public string packageName;
            public EditorWindow window;
            public Array items;
            public readonly List<Entry> entries = new List<Entry>();
            public bool includeShared;
            public bool overwriteEdited;
        }

        internal static Session current;
        private static double nextPoll;
        private static bool warnedBroken;
        private static bool? cachedEnabled;

        static ImportAutoSorterGuard()
        {
            EditorApplication.update -= Poll;
            EditorApplication.update += Poll;
            AssetDatabase.importPackageCompleted -= OnImportCompleted;
            AssetDatabase.importPackageCompleted += OnImportCompleted;
            AssetDatabase.importPackageCancelled -= OnImportCancelled;
            AssetDatabase.importPackageCancelled += OnImportCancelled;
            AssetDatabase.importPackageFailed -= OnImportFailed;
            AssetDatabase.importPackageFailed += OnImportFailed;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;

            // 記録の途中でドメインリロードが起きた場合は、残っている分をあらためて記録する
            if (!string.IsNullOrEmpty(SessionState.GetString(RecordQueueKey, "")))
                ScheduleRecord();
        }

        private static void OnBeforeAssemblyReload()
        {
            if (current != null) SavePendingGuids(current);
        }

        internal static bool Enabled
        {
            get
            {
                if (!cachedEnabled.HasValue) cachedEnabled = EditorPrefs.GetBool(EnabledPrefKey, true);
                return cachedEnabled.Value;
            }
            set
            {
                if (cachedEnabled.HasValue && cachedEnabled.Value == value) return;
                cachedEnabled = value;
                EditorPrefs.SetBool(EnabledPrefKey, value);
                if (!value)
                {
                    current = null;
                    ClearPendingGuids();
                    ImportAutoSorterGuardWindow.CloseIfOpen();
                }
            }
        }

        internal static void RevealRecord()
        {
            if (File.Exists(RecordPath))
                EditorUtility.RevealInFinder(RecordPath);
            else
                Debug.Log($"{LogPrefix} 記録はまだありません（一度インポートすると {RecordPath} に作られます）");
        }

        private static bool ReflectionReady =>
            ItemType != null && !ItemType.IsValueType &&
            ItemsField != null && TreeField != null && PackageNameField != null && GuidField != null &&
            DestinationField != null && ExistingField != null &&
            EnabledField != null && EnabledField.FieldType == typeof(int) &&
            IsFolderField != null && ExistsField != null && ChangedField != null;

        private static readonly Func<List<EditorWindow>> ActiveWindows = CreateActiveWindowsGetter();

        private static Func<List<EditorWindow>> CreateActiveWindowsGetter()
        {
            try
            {
                var getter = typeof(EditorWindow)
                    .GetProperty("activeEditorWindows", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetGetMethod(true);
                return getter == null ? null : (Func<List<EditorWindow>>)Delegate.CreateDelegate(typeof(Func<List<EditorWindow>>), getter);
            }
            catch (Exception)
            {
                return null; // 型が変わっていたら、下の全体検索を使う
            }
        }

        // Resources.FindObjectsOfTypeAllは読み込み済みの全オブジェクトを調べるので、大きいプロジェクトでは0.2秒ごとに数ms止まる。
        // Unityが持つ「開いているウィンドウの一覧」(内部API。2022.3.22f1で確認)を見る。無いUnityでは今までの探し方に戻る。
        // 間隔を延ばす案は、チェックを外す前にImportを押せる時間が延びるので却下(2026-12-23)
        private static EditorWindow FindOpenWindow(Type type)
        {
            var windows = ActiveWindows?.Invoke();
            if (windows == null) return Resources.FindObjectsOfTypeAll(type).FirstOrDefault() as EditorWindow;
            foreach (var w in windows)
                if (w != null && type.IsInstanceOfType(w)) return w;
            return null;
        }

        private static void Poll()
        {
            if (!Enabled || EditorApplication.timeSinceStartup < nextPoll) return;
            nextPoll = EditorApplication.timeSinceStartup + PollInterval;

            if (!ReflectionReady)
            {
                if (!warnedBroken)
                {
                    warnedBroken = true;
                    Debug.LogWarning($"{LogPrefix} このUnityではインポート画面の内部構造が想定と異なるため動作しません。");
                }
                return;
            }

            try
            {
                var window = FindOpenWindow(ImportWindowType);
                if (window == null)
                {
                    // ウィンドウ消失時は補助画面だけ閉じる(ドメインリロード後のハッシュ記録用SessionStateは完了イベントまで保持する)
                    if (current != null)
                    {
                        SavePendingGuids(current);
                        current = null;
                    }
                    if (FindOpenWindow(typeof(ImportAutoSorterGuardWindow)) != null)
                        ImportAutoSorterGuardWindow.CloseIfOpen();
                    return;
                }

                var items = ItemsField.GetValue(window) as Array;
                if (items == null) return;

                if (current != null && ReferenceEquals(items, current.items))
                {
                    return;
                }

                var packageName = PackageNameField.GetValue(window) as string ?? "";
                var nextSession = new Session { packageName = packageName, window = window, items = items };
                var added = Classify(items, out bool hasProjectSettingsOnly);
                if (added.Count == 0)
                {
                    current = nextSession;
                    // ProjectSettings のみの Step 2 では Step 1 で保存した Assets 側 GUID 群を消さずに維持する
                    if (!hasProjectSettingsOnly)
                        ClearPendingGuids();
                    ImportAutoSorterGuardWindow.CloseIfOpen();
                    return;
                }

                // 変更対象が1件も無い（Nothing to import! 状態）場合は空の補助画面を開かない
                bool hasActionable = added.Any(e => e.category != Category.Unchanged);
                nextSession.entries.AddRange(added);
                if (!hasActionable)
                {
                    current = nextSession;
                    SavePendingGuids(current);
                    ImportAutoSorterGuardWindow.CloseIfOpen();
                    return;
                }

                Apply(nextSession);
                current = nextSession;
                SavePendingGuids(current);
                LogSession(current, added);
                ImportAutoSorterGuardWindow.Open(window);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{LogPrefix} インポート画面の監視中にエラーが発生しました: {ex.Message}");
            }
        }

        private static List<Entry> Classify(Array items, out bool hasProjectSettingsOnly)
        {
            hasProjectSettingsOnly = false;
            var record = LoadRecord();
            var libInstalledCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var registeredPackages = GetRegisteredPackageNames();
            var managedPackages = GetManagedPackages();
            var hashBuffer = new byte[64 * 1024];
            var result = new List<Entry>();
            bool sawProjectSettings = false;

            foreach (var item in items)
            {
                if (item == null || (bool)IsFolderField.GetValue(item)) continue;
                var destination = DestinationField.GetValue(item) as string ?? "";
                if (destination.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase))
                {
                    sawProjectSettings = true;
                    continue;
                }

                var exists = (bool)ExistsField.GetValue(item);
                var changed = (bool)ChangedField.GetValue(item);
                var existing = exists ? ExistingField.GetValue(item) as string ?? "" : "";
                var guid = GuidField.GetValue(item) as string ?? "";

                // 新形式（"size:sha1"）で記録済みの場合のみ hasRecord = true とし、旧形式の記録は再記録で新形式へ移行できるようにする
                bool hasModernRecord = !string.IsNullOrEmpty(guid)
                    && record.TryGetValue(guid, out var existingRec)
                    && !string.IsNullOrEmpty(existingRec)
                    && existingRec.IndexOf(':') > 0;

                var entry = new Entry
                {
                    item = item, guid = guid, destination = destination, existing = existing,
                    hasRecord = hasModernRecord,
                };
                if (IsShared(exists ? existing : destination, exists, libInstalledCache, registeredPackages, managedPackages) && (!exists || changed))
                {
                    entry.category = Category.Shared;
                }
                else if (!exists)
                {
                    entry.category = Category.New;
                }
                else if (!changed)
                {
                    entry.category = Category.Unchanged;
                }
                else if (!record.TryGetValue(guid, out var recorded))
                {
                    entry.category = Category.Unknown;
                }
                else
                {
                    entry.category = ClassifyAgainstRecorded(existing, recorded, hashBuffer);
                }
                result.Add(entry);
            }
            hasProjectSettingsOnly = result.Count == 0 && sawProjectSettings;
            return result;
        }

        // 記録値（新形式 "size:sha1" または旧形式 "sha1"）と照合し、サイズ不一致時はSHA-1計算を省略して編集済みと判定する
        private static Category ClassifyAgainstRecorded(string existingPath, string recorded, byte[] hashBuffer)
        {
            if (string.IsNullOrEmpty(existingPath) || string.IsNullOrEmpty(recorded) || !File.Exists(existingPath))
                return Category.Unknown;

            string expectedHash = recorded;
            int sep = recorded.IndexOf(':');
            if (sep > 0 && long.TryParse(recorded.Substring(0, sep), out var recordedSize) && recordedSize >= 0)
            {
                try
                {
                    if (new FileInfo(existingPath).Length != recordedSize)
                        return Category.Edited;
                }
                catch
                {
                    return Category.Unknown;
                }
                expectedHash = recorded.Substring(sep + 1);
            }
            if (string.IsNullOrEmpty(expectedHash)) return Category.Unknown;

            var currentHash = TryHashFile(existingPath, hashBuffer, out _);
            if (currentHash == null) return Category.Unknown;
            return string.Equals(currentHash, expectedHash, StringComparison.OrdinalIgnoreCase)
                ? Category.Updated
                : Category.Edited;
        }

        private static bool IsShared(string path, bool exists, Dictionary<string, bool> cache, HashSet<string> registeredPackages, Func<string, bool> managedPackages)
        {
            if (path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
            {
                // Packages直下のファイル(manifest.json等)は、プロジェクト自身の設定なので守る
                int slash = path.IndexOf('/', "Packages/".Length);
                if (slash < 0) return true;
                var id = path.Substring("Packages/".Length, slash - "Packages/".Length);
                return SharedPackagePrefixes.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || managedPackages(id);
            }
            foreach (var (folder, packageIds) in SharedFolders)
            {
                if (!path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
                if (exists) return true;
                if (!cache.TryGetValue(folder, out var installed))
                {
                    installed = IsLibraryInstalled(folder, packageIds, registeredPackages);
                    cache[folder] = installed;
                }
                return installed;
            }
            return false;
        }

        // VCC・ALCOM(vpm-manifest.json)かUnityのPackage Managerが管理しているパッケージか。
        // ほかの物(.unitypackageで配る、自分のPackagesフォルダを持つツール)まで外すと、新規では入らず、更新では古いまま残る(2026-12-27、インポート画面で確認)。
        // 判定はパッケージ単位。ファイル単位にすると、更新で新しいファイルだけが入って混ざる
        private static Func<string, bool> GetManagedPackages()
        {
            const string vpmPath = "Packages/vpm-manifest.json";
            string vpm = null;
            bool unreadable = false;
            try
            {
                if (File.Exists(vpmPath))
                {
                    vpm = File.ReadAllText(vpmPath);
                    unreadable = JsonUtility.FromJson<VpmManifest>(vpm) == null;
                }
            }
            catch
            {
                unreadable = true;
            }
            var byUnity = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var pkg in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
                    if (pkg.source != UnityEditor.PackageManager.PackageSource.Embedded) byUnity.Add(pkg.name);
            }
            catch
            {
                unreadable = true;
            }
            return id => byUnity.Contains(id)
                // gitで開発中のパッケージは、コミットしていない変更を上書きしない
                || Directory.Exists(Path.Combine("Packages", id, ".git")) || File.Exists(Path.Combine("Packages", id, ".git"))
                // 管理の記録を読めない時は、前と同じく、今ある物を守る
                || unreadable && Directory.Exists(Path.Combine("Packages", id))
                || vpm != null && System.Text.RegularExpressions.Regex.IsMatch(vpm, "\"" + System.Text.RegularExpressions.Regex.Escape(id) + "\"\\s*:", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // 中身は読まない。JSONとして読めるかを確かめるためだけの型
        [Serializable]
        private class VpmManifest { }

        private static HashSet<string> GetRegisteredPackageNames()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var pkg in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
                {
                    if (!string.IsNullOrEmpty(pkg.name)) set.Add(pkg.name);
                }
            }
            catch
            {
                // PackageManager API が取得できない環境ではディレクトリ判定へフォールバックする
            }
            return set;
        }

        private static bool IsLibraryInstalled(string folder, string[] packageIds, HashSet<string> registeredPackages)
        {
            foreach (var id in packageIds)
            {
                if (registeredPackages != null && registeredPackages.Contains(id)) return true;
                if (Directory.Exists(Path.Combine("Packages", id))) return true;
            }
            if (!Directory.Exists(folder)) return false;
            try
            {
                return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Any(f => f.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)
                           || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                           || f.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                           || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        internal static void Apply(Session session)
        {
            if (session == null) return;
            foreach (var entry in session.entries)
            {
                if (entry.category == Category.Shared)
                    entry.Enabled = session.includeShared;
                else if (entry.category == Category.Edited)
                    entry.Enabled = session.overwriteEdited;
            }
            FinishApply(session);
        }

        internal static void ApplyCategory(Session session, Category category, bool enabled)
        {
            if (session == null) return;
            foreach (var entry in session.entries)
            {
                if (entry.category == category)
                    entry.Enabled = enabled;
            }
            FinishApply(session);
        }

        private static void FinishApply(Session session)
        {
            SavePendingGuids(session);
            if (session.window == null) return;
            TreeField.SetValue(session.window, null);
            session.window.Repaint();
        }

        // ドメインリロードをまたいでも OnImportCompleted でハッシュ記録できるよう SessionState へ保存する
        // 変化なし（パッケージと同じ内容）で記録済みのファイルは、記録が変わらないので計算しない
        private static void SavePendingGuids(Session session)
        {
            // 中身が空のセッション（ProjectSettingsだけの Step 2 など）で、Step 1 で保存した記録予定を上書きしない
            if (session == null || session.entries.Count == 0) return;
            var targets = session.entries
                .Where(e => e.category != Category.Shared && !string.IsNullOrEmpty(e.guid) && e.Enabled)
                .Where(e => !(e.category == Category.Unchanged && e.hasRecord))
                .Select(e => e.guid)
                .Distinct()
                .ToList();
            SessionState.SetString(PendingPackageKey, session.packageName ?? "");
            SessionState.SetString(PendingGuidsKey, string.Join("\n", targets));
        }

        private static void ClearPendingGuids()
        {
            SessionState.SetString(PendingPackageKey, "");
            SessionState.SetString(PendingGuidsKey, "");
        }

        private static void LogSession(Session session, List<Entry> added)
        {
            int Count(Category c) => added.Count(e => e.category == c);
            var lines = new List<string>
            {
                $"{LogPrefix} 「{session.packageName}」を分類しました: 共有ライブラリ{Count(Category.Shared)}件・編集済み{Count(Category.Edited)}件を外し、" +
                $"要確認{Count(Category.Unknown)}件・更新{Count(Category.Updated)}件・新規{Count(Category.New)}件はチェックのままです"
            };
            foreach (var e in added.Where(e => e.category == Category.Shared || e.category == Category.Edited || e.category == Category.Unknown))
                lines.Add($"  {Label(e.category)}: {(e.existing != "" ? e.existing : e.destination)}");
            Debug.Log(string.Join("\n", lines));
        }

        internal static string Label(Category c)
        {
            switch (c)
            {
                case Category.Shared: return "共有ライブラリ";
                case Category.Edited: return "編集済み";
                case Category.Unknown: return "要確認";
                case Category.Updated: return "更新（未編集）";
                case Category.New: return "新規";
                default: return "変化なし";
            }
        }

        private static void OnImportCompleted(string packageName)
        {
            if (current != null) SavePendingGuids(current);
            current = null;
            ImportAutoSorterGuardWindow.CloseIfOpen();

            var pendingPkg = SessionState.GetString(PendingPackageKey, "");
            var rawGuids = SessionState.GetString(PendingGuidsKey, "");

            if (string.IsNullOrEmpty(rawGuids))
            {
                ClearPendingGuids();
                return;
            }
            if (!string.IsNullOrEmpty(pendingPkg) && !string.IsNullOrEmpty(packageName)
                && !string.Equals(StripUnityPackageExt(pendingPkg), StripUnityPackageExt(packageName), StringComparison.OrdinalIgnoreCase))
                return;

            ClearPendingGuids();

            // 記録が済むまで SessionState に残す。続けてインポートした場合は前の残りに足す
            var queued = SessionState.GetString(RecordQueueKey, "");
            SessionState.SetString(RecordQueueKey, string.IsNullOrEmpty(queued) ? rawGuids : queued + "\n" + rawGuids);
            SessionState.SetString(RecordQueuePkgKey, packageName ?? "");
            ScheduleRecord();
        }

        private static void ScheduleRecord()
        {
            EditorApplication.delayCall -= RecordQueuedHashes;
            EditorApplication.delayCall += RecordQueuedHashes;
        }

        // インポートしたファイルの内容をメインスレッドで記録する（進捗バーを出し、終わるまで他の操作と重ならないようにする）
        private static void RecordQueuedHashes()
        {
            var raw = SessionState.GetString(RecordQueueKey, "");
            var packageName = SessionState.GetString(RecordQueuePkgKey, "");
            if (string.IsNullOrEmpty(raw)) return;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                ScheduleRecord();
                return;
            }

            var targets = raw.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            bool shouldClearQueue = true;
            try
            {
                var record = LoadRecord();
                var buf = new byte[64 * 1024];
                var progressTimer = System.Diagnostics.Stopwatch.StartNew();
                var count = 0;
                for (var i = 0; i < targets.Count; i++)
                {
                    var guid = targets[i];
                    var path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;

                    if (i == 0 || progressTimer.ElapsedMilliseconds >= 100)
                    {
                        EditorUtility.DisplayProgressBar("Import Auto Sorter", $"インポートした内容を記録中（{i + 1}/{targets.Count}）", (float)i / targets.Count);
                        progressTimer.Restart();
                    }

                    var hash = TryHashFile(path, buf, out var fileSize);
                    if (hash == null) continue;
                    record[guid] = $"{fileSize}:{hash}";
                    count++;
                }

                if (count > 0)
                {
                    // 削除済みアセットの記録を掃除してJSON肥大化を防ぐ
                    var staleKeys = record.Keys
                        .Where(g => string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(g)))
                        .ToList();
                    foreach (var k in staleKeys) record.Remove(k);

                    // 保存に失敗しても、GUIDだけを残して後で読み直さない。読み直すまでに利用者が編集すると、
                    // 編集後の内容を「インポートした時の内容」として記録してしまう(2026-12-16)。
                    // 今回の分は記録しないで捨てる(次のインポートでは記録の無い物として扱われる)
                    if (SaveRecord(record))
                        Debug.Log($"{LogPrefix} 「{packageName}」の{count}件の内容を記録しました（次回のインポートで編集済みかを判定します）");
                    else
                        Debug.LogWarning($"{LogPrefix} 「{packageName}」の編集判定用の記録を保存できなかったため、今回の記録をスキップしました。");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{LogPrefix} インポート後の記録保存に失敗しました: {ex.Message}");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (shouldClearQueue)
                {
                    SessionState.SetString(RecordQueueKey, "");
                    SessionState.SetString(RecordQueuePkgKey, "");
                }
            }
        }

        private static string StripUnityPackageExt(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            var fileName = Path.GetFileName(name);
            const string ext = ".unitypackage";
            return fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - ext.Length)
                : fileName;
        }

        private static void OnImportCancelled(string packageName)
        {
            current = null;
            ClearPendingGuids();
            ImportAutoSorterGuardWindow.CloseIfOpen();
        }

        private static void OnImportFailed(string packageName, string errorMessage)
        {
            current = null;
            ClearPendingGuids();
            ImportAutoSorterGuardWindow.CloseIfOpen();
        }

        // 巨大ファイルでもメモリを圧迫しないようチャンク読み込みでSHA-1を算出する
        private static string TryHashFile(string path, byte[] buf, out long fileSize)
        {
            fileSize = -1;
            try
            {
                fileSize = new FileInfo(path).Length;
                using (var sha = SHA1.Create())
                {
                    HashStreamInto(sha, path, buf);
                    var metaPath = path + ".meta";
                    if (File.Exists(metaPath)) HashStreamInto(sha, metaPath, buf);
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    return BitConverter.ToString(sha.Hash).Replace("-", "");
                }
            }
            catch
            {
                return null;
            }
        }

        private static void HashStreamInto(HashAlgorithm sha, string filePath, byte[] buf)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                    sha.TransformBlock(buf, 0, read, null, 0);
            }
        }

        [Serializable]
        private class RecordFile
        {
            public List<string> guids = new List<string>();
            public List<string> hashes = new List<string>();
        }

        private static Dictionary<string, string> LoadRecord()
        {
            var dict = new Dictionary<string, string>();
            if (!File.Exists(RecordPath)) return dict;
            try
            {
                var file = JsonUtility.FromJson<RecordFile>(File.ReadAllText(RecordPath, Encoding.UTF8));
                if (file == null || file.guids == null || file.hashes == null) return dict;
                for (var i = 0; i < Math.Min(file.guids.Count, file.hashes.Count); i++)
                    if (!string.IsNullOrEmpty(file.guids[i])) dict[file.guids[i]] = file.hashes[i];
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{LogPrefix} 記録ファイルの読み込みに失敗したため空の状態から続行します: {ex.Message}");
            }
            return dict;
        }

        private static bool SaveRecord(Dictionary<string, string> dict)
        {
            try
            {
                var file = new RecordFile();
                foreach (var pair in dict.OrderBy(p => p.Key))
                {
                    file.guids.Add(pair.Key);
                    file.hashes.Add(pair.Value);
                }
                var dir = Path.GetDirectoryName(RecordPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var temp = RecordPath + ".tmp";
                File.WriteAllText(temp, JsonUtility.ToJson(file, false), new UTF8Encoding(false));
                if (File.Exists(RecordPath)) File.Replace(temp, RecordPath, null);
                else File.Move(temp, RecordPath);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"{LogPrefix} 記録ファイルの保存に失敗しました: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>インポート画面の左隣に表示する上書き保護の補助画面。インポート画面が閉じると連動して閉じる。</summary>
    internal class ImportAutoSorterGuardWindow : EditorWindow
    {
        private static readonly ImportAutoSorterGuard.Category[] ShownCategories =
        {
            ImportAutoSorterGuard.Category.Shared,
            ImportAutoSorterGuard.Category.Edited,
            ImportAutoSorterGuard.Category.Unknown,
            ImportAutoSorterGuard.Category.Updated,
            ImportAutoSorterGuard.Category.New,
        };

        private const int MaxEntriesPerCategory = 200;

        private readonly Dictionary<ImportAutoSorterGuard.Category, bool> foldouts = new Dictionary<ImportAutoSorterGuard.Category, bool>
        {
            { ImportAutoSorterGuard.Category.Shared, true },
            { ImportAutoSorterGuard.Category.Edited, true },
            { ImportAutoSorterGuard.Category.Unknown, true },
        };
        private Vector2 scroll;
        private ImportAutoSorterGuard.Session cachedSession;
        private readonly Dictionary<ImportAutoSorterGuard.Category, List<ImportAutoSorterGuard.Entry>> cachedByCategory =
            new Dictionary<ImportAutoSorterGuard.Category, List<ImportAutoSorterGuard.Entry>>();
        private ImportAutoSorterGuard.Session lastFingerprintSession;
        private uint lastEnabledFingerprint;
        private double nextFingerprintCheck;
        private static Rect lastImportRect;

        internal static void Open(EditorWindow importWindow = null)
        {
            var window = GetWindow<ImportAutoSorterGuardWindow>(true, "インポート上書き保護", false);
            window.minSize = new Vector2(420, 300);
            if (importWindow != null) SnapLeftOf(importWindow, true);
            window.Repaint();
        }

        // guard: 補助画面の側から呼ぶ時は自分を渡す。インポート画面が動いていなければ、補助画面を探す前に戻る
        // (OnInspectorUpdateから毎秒10回、毎回FindObjectsOfTypeAllで探していた。2026-12-16)
        internal static void SnapLeftOf(EditorWindow importWindow, bool force = false, ImportAutoSorterGuardWindow guard = null)
        {
            if (importWindow == null) return;
            var ir = importWindow.position;
            if (!force
                && Vector2.Distance(lastImportRect.position, ir.position) <= 1f
                && Vector2.Distance(lastImportRect.size, ir.size) <= 1f)
            {
                return;
            }
            if (guard == null)
            {
                if (!HasOpenInstances<ImportAutoSorterGuardWindow>()) return;
                guard = Resources.FindObjectsOfTypeAll<ImportAutoSorterGuardWindow>().FirstOrDefault();
                if (guard == null) return;
            }
            lastImportRect = ir;

            float w = Mathf.Max(420f, guard.position.width > 100f ? guard.position.width : 420f);
            float h = Mathf.Max(300f, ir.height);
            // メインモニター(ir.x >= 0)の左端ではみ出す場合は右隣に配置し、左サブモニター(ir.x < 0)ではそのまま左隣に配置する
            float targetX = ir.x - w - 4f;
            if (ir.x >= 0f && targetX < 0f)
                targetX = ir.xMax + 4f;
            var target = new Rect(targetX, ir.y, w, h);
            if (Vector2.Distance(guard.position.position, target.position) > 1f || Mathf.Abs(guard.position.height - target.height) > 1f)
                guard.position = target;
        }

        internal static void CloseIfOpen()
        {
            lastImportRect = Rect.zero;
            foreach (var w in Resources.FindObjectsOfTypeAll<ImportAutoSorterGuardWindow>())
                if (w != null) w.Close();
        }

        private void EnsureCategoryCache(ImportAutoSorterGuard.Session session)
        {
            if (ReferenceEquals(cachedSession, session)) return;
            cachedSession = session;
            cachedByCategory.Clear();
            foreach (var cat in ShownCategories) cachedByCategory[cat] = new List<ImportAutoSorterGuard.Entry>();
            foreach (var e in session.entries)
            {
                if (cachedByCategory.TryGetValue(e.category, out var list))
                    list.Add(e);
            }
        }

        private void OnGUI()
        {
            var session = ImportAutoSorterGuard.current;
            if (session == null || session.window == null)
            {
                EditorGUILayout.HelpBox("インポート画面が開いていません。", MessageType.Info);
                return;
            }

            EnsureCategoryCache(session);

            EditorGUILayout.LabelField(session.packageName, EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("外した項目は Unity のインポート画面で手動で入れ直すこともできます。最後に「Import」を押すまで何も変わりません。", MessageType.None);

            bool nextShared = EditorGUILayout.ToggleLeft("共有ライブラリもインポートする（VPM版より古い版で上書き・二重導入になる場合があります）", session.includeShared);
            if (nextShared != session.includeShared)
            {
                session.includeShared = nextShared;
                ImportAutoSorterGuard.ApplyCategory(session, ImportAutoSorterGuard.Category.Shared, nextShared);
            }

            bool nextEdited = EditorGUILayout.ToggleLeft("編集済みファイルもパッケージの内容で上書きする", session.overwriteEdited);
            if (nextEdited != session.overwriteEdited)
            {
                session.overwriteEdited = nextEdited;
                ImportAutoSorterGuard.ApplyCategory(session, ImportAutoSorterGuard.Category.Edited, nextEdited);
            }

            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var category in ShownCategories)
            {
                if (!cachedByCategory.TryGetValue(category, out var list) || list.Count == 0) continue;
                foldouts.TryGetValue(category, out var open);
                foldouts[category] = EditorGUILayout.Foldout(open, $"{ImportAutoSorterGuard.Label(category)}（{list.Count}件）", true);
                if (!foldouts[category]) continue;
                using (new EditorGUI.IndentLevelScope())
                {
                    int shown = Mathf.Min(list.Count, MaxEntriesPerCategory);
                    for (int i = 0; i < shown; i++)
                    {
                        var entry = list[i];
                        var path = entry.existing != "" ? entry.existing : entry.destination;
                        var mark = entry.Enabled ? "インポート" : "除外";
                        if (GUILayout.Button($"[{mark}] {path}", EditorStyles.label) && entry.existing != "")
                            EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(entry.existing));
                    }
                    if (list.Count > MaxEntriesPerCategory)
                    {
                        EditorGUILayout.LabelField($"…他 {list.Count - MaxEntriesPerCategory}件（詳細はインポート画面で確認できます）", EditorStyles.miniLabel);
                    }
                }
            }
            EditorGUILayout.EndScrollView();
        }

        private void OnInspectorUpdate()
        {
            var session = ImportAutoSorterGuard.current;
            if (session == null || session.window == null)
            {
                Close();
                return;
            }
            SnapLeftOf(session.window, false, this);
            if (EditorApplication.timeSinceStartup < nextFingerprintCheck) return;
            nextFingerprintCheck = EditorApplication.timeSinceStartup + 0.4;
            // セッション参照と全エントリの有効状態ビット列を FNV-1a で軽量ハッシュ化し、同数入れ替えも確実に検知する
            uint fp = 2166136261u;
            var entries = session.entries;
            for (int i = 0; i < entries.Count; i++)
            {
                fp ^= entries[i].Enabled ? 1u : 0u;
                fp *= 16777619u;
            }
            if (!ReferenceEquals(session, lastFingerprintSession) || fp != lastEnabledFingerprint)
            {
                lastFingerprintSession = session;
                lastEnabledFingerprint = fp;
                Repaint();
            }
        }
    }
}
