using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ImportAutoSorter
{
    /// <summary>
    /// インポート時の振り分け確認ウィンドウ。
    /// 自動判定結果と1行根拠を表示し、判定が違えばジャンルやフォルダを手動で変えて移動できる。
    /// </summary>
    internal class ImportAutoSorterWindow : EditorWindow
    {
        [SerializeField] private string packageName;
        [SerializeField] private List<string> moveTargets = new List<string>();
        [SerializeField] private List<string> allImported = new List<string>();
        [SerializeField] private ImportAutoSorterClassifier.ClassifyResult result;
        [SerializeField] private AssetGenre selectedGenre;
        [SerializeField] private string targetFolder;
        [SerializeField] private bool mergeIntoExisting;
        [SerializeField] private bool pullPriorMaterialFolder;
        [SerializeField] private bool usingMatchedBodyTarget;
        [SerializeField] private bool showDetails;
        private Vector2 scroll;
        private string cachedCollisionTarget;
        private List<string> cachedCollisions = new List<string>();

        internal static void ShowForImport(string packageName, List<string> moveTargets, List<string> allImported, ImportAutoSorterClassifier.ClassifyResult result)
        {
            var w = CreateInstance<ImportAutoSorterWindow>();
            w.titleContent = new GUIContent("インポート振り分け確認");
            w.packageName = packageName;
            w.moveTargets = moveTargets ?? new List<string>();
            w.allImported = allImported ?? new List<string>();
            w.result = result ?? new ImportAutoSorterClassifier.ClassifyResult();
            w.selectedGenre = w.result.genre;
            if (!string.IsNullOrEmpty(w.result.matchedBodyFolder))
            {
                // 対応する本体フォルダが見つかった場合:
                // 移動対象が「Assets/<先頭階層>」で本体相対パスの先頭階層と一致すれば設定ルートへマージ（2階層構成の二重入れ子防止）、
                // 移動対象がすべて本体フォルダ名と一致すればその親へマージ、それ以外は本体フォルダ内へ配置
                string bodyParent = Path.GetDirectoryName(w.result.matchedBodyFolder)?.Replace('\\', '/') ?? w.result.matchedBodyFolder;
                string bodyLeaf = Path.GetFileName(w.result.matchedBodyFolder);
                string relFirst = !string.IsNullOrEmpty(w.result.matchedBodyRel)
                    ? w.result.matchedBodyRel.Split('/')[0]
                    : "";
                bool allFolders = w.moveTargets.Count > 0 && w.moveTargets.All(AssetDatabase.IsValidFolder);
                bool matchesRootFirst = allFolders
                    && !string.IsNullOrEmpty(w.result.matchedBodyRoot)
                    && !string.IsNullOrEmpty(relFirst)
                    && w.moveTargets.All(t => string.Equals(ImportAutoSorterWatcher.NormalizeAssetPath(t), "Assets/" + relFirst, StringComparison.OrdinalIgnoreCase));
                bool allSameLeaf = allFolders
                    && w.moveTargets.All(t => string.Equals(Path.GetFileName(t), bodyLeaf, StringComparison.OrdinalIgnoreCase));

                if (matchesRootFirst)
                    w.targetFolder = w.result.matchedBodyRoot;
                else if (allSameLeaf)
                    w.targetFolder = bodyParent;
                else
                    w.targetFolder = w.result.matchedBodyFolder;
                w.mergeIntoExisting = true;
                w.usingMatchedBodyTarget = true;
            }
            else
            {
                w.targetFolder = ImportAutoSorterSettings.GetRule(w.selectedGenre).targetFolder;
                w.mergeIntoExisting = false;
                w.usingMatchedBodyTarget = false;
            }
            w.pullPriorMaterialFolder = !string.IsNullOrEmpty(w.result.matchedPriorMaterialFolder);
            w.minSize = new Vector2(460f, 360f);
            w.position = new Rect(Screen.currentResolution.width * 0.3f, Screen.currentResolution.height * 0.25f, 540f, 430f);
            w.ShowUtility();
        }

        private void OnFocus()
        {
            cachedCollisionTarget = null;
        }

        private void OnGUI()
        {
            if (result == null)
            {
                Close();
                return;
            }
            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape)
            {
                Close();
                return;
            }

            scroll = EditorGUILayout.BeginScrollView(scroll);

            // パッケージ情報
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("インポート完了", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("パッケージ", string.IsNullOrEmpty(packageName) ? "（不明）" : packageName);
                EditorGUILayout.LabelField("移動対象", $"{moveTargets.Count}件（全{allImported.Count}アセット）");
                showDetails = EditorGUILayout.Foldout(showDetails, "移動対象のパスを表示", true);
                if (showDetails)
                {
                    EditorGUI.indentLevel++;
                    foreach (var t in moveTargets.Take(20))
                        EditorGUILayout.LabelField(t, EditorStyles.miniLabel);
                    if (moveTargets.Count > 20)
                        EditorGUILayout.LabelField($"…他 {moveTargets.Count - 20}件", EditorStyles.miniLabel);
                    EditorGUI.indentLevel--;
                }
            }

            // 自動判定結果と根拠
            EditorGUILayout.Space(4);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField($"自動判定: {ImportAutoSorterSettings.GenreLabel(result.genre)}", EditorStyles.boldLabel);
                EditorGUILayout.LabelField($"根拠: {result.reason}", EditorStyles.wordWrappedMiniLabel);
                if (!string.IsNullOrEmpty(result.matchedBodyFolder))
                    EditorGUILayout.HelpBox($"対応する本体フォルダ（{ImportAutoSorterSettings.GenreLabel(result.matchedBodyGenre)}）を検出しました:\n{result.matchedBodyFolder}", MessageType.Info);
                if (!string.IsNullOrEmpty(result.matchedPriorMaterialFolder))
                    EditorGUILayout.HelpBox($"先に振り分けたマテリアルフォルダを検出しました:\n{result.matchedPriorMaterialFolder}", MessageType.Info);
                foreach (var warn in result.warnings)
                    EditorGUILayout.HelpBox(warn, MessageType.Warning);
            }

            // ジャンル・移動先の手動切り替え
            EditorGUILayout.Space(4);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("振り分け先（違っていれば変更できます）", EditorStyles.boldLabel);

                var rules = ImportAutoSorterSettings.Data.rules.Where(r => r.enabled).ToList();
                int cols = 3;
                for (int i = 0; i < rules.Count; i += cols)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        for (int j = i; j < Math.Min(i + cols, rules.Count); j++)
                        {
                            var r = rules[j];
                            bool active = selectedGenre == r.genre;
                            var prevBg = GUI.backgroundColor;
                            if (active) GUI.backgroundColor = new Color(0.45f, 0.72f, 1f);
                            if (GUILayout.Button(ImportAutoSorterSettings.GenreLabel(r.genre), GUILayout.Height(24)))
                            {
                                selectedGenre = r.genre;
                                targetFolder = r.targetFolder;
                                mergeIntoExisting = false;
                                pullPriorMaterialFolder = false;
                                usingMatchedBodyTarget = false;
                            }
                            GUI.backgroundColor = prevBg;
                        }
                    }
                }

                EditorGUILayout.Space(4);
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("移動先フォルダ", GUILayout.Width(95));
                    // 手入力・D&D・参照で移動先を変えたら、本体フォルダへの合流の印も外す(ジャンルのボタンと同じ扱い)。
                    // 外さないと、合流の強調や合流の処理が今の移動先と食い違った(2026-12-16)
                    var newTarget = ImportAutoSorterGui.DrawFolderSelector(targetFolder, true);
                    if (!string.Equals(newTarget, targetFolder, StringComparison.Ordinal))
                    {
                        targetFolder = newTarget;
                        usingMatchedBodyTarget = false;
                        cachedCollisionTarget = null;
                    }
                }

                // 同名フォルダ衝突プレビュー＋既存フォルダへの合流（マージ）オプション（移動先が変わった時のみ再計算）
                var normTarget = ImportAutoSorterWatcher.NormalizeAssetPath(targetFolder);
                if (!string.Equals(normTarget, cachedCollisionTarget, StringComparison.OrdinalIgnoreCase))
                {
                    cachedCollisionTarget = normTarget;
                    cachedCollisions = (!string.IsNullOrEmpty(normTarget) && AssetDatabase.IsValidFolder(normTarget))
                        ? moveTargets
                            .Select(ImportAutoSorterWatcher.NormalizeAssetPath)
                            .Where(s => AssetDatabase.IsValidFolder(s))
                            .Select(s => new { src = s, leaf = Path.GetFileName(s), dst = $"{normTarget}/{Path.GetFileName(s)}" })
                            .Where(x => !string.Equals(x.src, x.dst, StringComparison.OrdinalIgnoreCase) && AssetDatabase.IsValidFolder(x.dst))
                            .Select(x => x.leaf)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList()
                        : new List<string>();
                }
                if (cachedCollisions.Count > 0)
                {
                    mergeIntoExisting = EditorGUILayout.ToggleLeft($"既存フォルダ（{string.Join(", ", cachedCollisions.Take(3))}）の中へ合流（マージ）して移動する", mergeIntoExisting);
                    if (!mergeIntoExisting)
                        EditorGUILayout.HelpBox("オフの場合は、別名（番号付き）の新しいフォルダとして移動します。", MessageType.None);
                }

                if (!string.IsNullOrEmpty(result.matchedPriorMaterialFolder))
                {
                    pullPriorMaterialFolder = EditorGUILayout.ToggleLeft("先に振り分けたマテリアルフォルダも移動先へ合流（マージ）する", pullPriorMaterialFolder);
                }
            }

            EditorGUILayout.EndScrollView();

            // アクションボタン
            EditorGUILayout.Space(4);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("設定を開く", GUILayout.Width(90)))
                    ImportAutoSorterSettingsWindow.Open();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("そのまま（移動しない）", GUILayout.Width(150), GUILayout.Height(28)))
                {
                    Close();
                    return;
                }
                var prevBg = GUI.backgroundColor;
                bool matchedBodyActive = usingMatchedBodyTarget && !string.IsNullOrEmpty(result.matchedBodyFolder);
                bool skipHighlight = (!matchedBodyActive && ImportAutoSorterSettings.GetRule(selectedGenre).skipMoveByDefault)
                    || (result.hasScriptsOrShaders && selectedGenre != AssetGenre.Avatar);
                if (!skipHighlight) GUI.backgroundColor = new Color(0.45f, 0.85f, 0.55f);
                if (GUILayout.Button("このフォルダへ移動", GUILayout.Width(140), GUILayout.Height(28)))
                {
                    string priorFolder = pullPriorMaterialFolder ? result.matchedPriorMaterialFolder : null;
                    string priorRel = pullPriorMaterialFolder ? result.matchedPriorMaterialRel : null;
                    string bodyFolder = usingMatchedBodyTarget ? result.matchedBodyFolder : null;
                    string bodyRoot = usingMatchedBodyTarget ? result.matchedBodyRoot : null;
                    string bodyRel = usingMatchedBodyTarget ? result.matchedBodyRel : null;
                    if (ImportAutoSorterWatcher.MoveTargets(moveTargets, targetFolder, ImportAutoSorterSettings.Data.wrapLooseRootFiles, packageName, out var err, mergeIntoExisting, priorFolder, priorRel, bodyFolder, bodyRoot, bodyRel))
                    {
                        if (!string.IsNullOrEmpty(err))
                            EditorUtility.DisplayDialog("Import Auto Sorter", "一部を移動できませんでした:\n" + err, "OK");
                        Close();
                        return;
                    }
                    else if (!string.IsNullOrEmpty(err))
                    {
                        cachedCollisionTarget = null;
                        EditorUtility.DisplayDialog("Import Auto Sorter", err, "OK");
                    }
                }
                GUI.backgroundColor = prevBg;
            }
        }
    }

    /// <summary>
    /// 振り分け先フォルダの設定・既存フォルダでの判定テスト・直前の移動を元に戻す画面。
    /// </summary>
    internal class ImportAutoSorterSettingsWindow : EditorWindow
    {
        private Vector2 scroll;
        private string testResultText = "";

        [MenuItem("Tools/Import Auto Sorter/設定", false, 100)]
        internal static void Open()
        {
            var w = GetWindow<ImportAutoSorterSettingsWindow>();
            w.titleContent = new GUIContent("Import Auto Sorter");
            w.minSize = new Vector2(500f, 380f);
            w.Show();
        }

        [MenuItem("Tools/Import Auto Sorter/直前の移動を元に戻す", false, 101)]
        private static void UndoMoveMenu() => ImportAutoSorterWatcher.UndoLastMove();

        [MenuItem("Tools/Import Auto Sorter/直前の移動を元に戻す", true)]
        private static bool UndoMoveValidate() => ImportAutoSorterWatcher.HasLastMove;

        private void OnGUI()
        {
            var data = ImportAutoSorterSettings.Data;
            scroll = EditorGUILayout.BeginScrollView(scroll);

            EditorGUI.BeginChangeCheck();

            EditorGUILayout.LabelField("基本設定", EditorStyles.boldLabel);
            data.enabled = EditorGUILayout.ToggleLeft("インポート時の自動振り分けを有効にする", data.enabled);
            data.wrapLooseRootFiles = EditorGUILayout.ToggleLeft("Assets直下の複数ファイルをフォルダにまとめる", data.wrapLooseRootFiles);
            data.skipOnUpdateImport = EditorGUILayout.ToggleLeft("既存フォルダへの上書きアップデート時は確認しない", data.skipOnUpdateImport);

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("インポート上書き保護", EditorStyles.boldLabel);
            // ここはPC全体の設定(EditorPrefs)なので、プロジェクトの設定ファイルを保存する変更の判定に数えない(2026-12-16)
            bool changedBeforeGuard = GUI.changed;
            using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
            {
                bool guardEnabled = EditorGUILayout.ToggleLeft("インポート画面で共有ライブラリ・編集済みファイルのチェックを自動で外す", ImportAutoSorterGuard.Enabled);
                if (guardEnabled != ImportAutoSorterGuard.Enabled)
                    ImportAutoSorterGuard.Enabled = guardEnabled;
                if (GUILayout.Button("記録ファイルを表示", GUILayout.Width(120)))
                    ImportAutoSorterGuard.RevealRecord();
            }
            GUI.changed = changedBeforeGuard;

            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("ジャンルごとの振り分け先フォルダ", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                foreach (var rule in data.rules)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        rule.enabled = EditorGUILayout.Toggle(rule.enabled, GUILayout.Width(18));
                        EditorGUILayout.LabelField(ImportAutoSorterSettings.GenreLabel(rule.genre), GUILayout.Width(155));
                        using (new EditorGUI.DisabledScope(!rule.enabled))
                        {
                            rule.targetFolder = ImportAutoSorterGui.DrawFolderSelector(rule.targetFolder, true);
                            rule.skipMoveByDefault = GUILayout.Toggle(rule.skipMoveByDefault, new GUIContent("強調なし", "確認画面で「このフォルダへ移動」ボタンの強調表示を外します"), EditorStyles.miniButton, GUILayout.Width(76));
                        }
                    }
                }
            }

            if (EditorGUI.EndChangeCheck())
                ImportAutoSorterSettings.Save();

            EditorGUILayout.Space(8);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!ImportAutoSorterWatcher.HasLastMove))
                {
                    if (GUILayout.Button("直前の移動を元に戻す", GUILayout.Width(160)))
                        ImportAutoSorterWatcher.UndoLastMove();
                }
                GUILayout.FlexibleSpace();
                // 全ジャンルの振り分け先がまとめて変わるので、押してすぐ実行せず確認を挟む(2026-12-16)
                if (GUILayout.Button("既定値に戻す", GUILayout.Width(110))
                    && EditorUtility.DisplayDialog("Import Auto Sorter", "すべての振り分け先と設定を既定値に戻しますか？", "既定値に戻す", "キャンセル"))
                {
                    ImportAutoSorterSettings.ResetToDefaults();
                    Repaint();
                }
            }

            // 既存フォルダでの判定テスト(移動は行わないドライラン)
            EditorGUILayout.Space(10);
            EditorGUILayout.LabelField("判定テスト（移動しません）", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("Projectウィンドウでフォルダを1つ選択してボタンを押すと、自動判定の結果とスコアを確認できます。", EditorStyles.wordWrappedMiniLabel);
                if (GUILayout.Button("選択中のフォルダを判定", GUILayout.Width(190)))
                {
                    RunTestOnSelection();
                }
                if (!string.IsNullOrEmpty(testResultText))
                {
                    EditorGUILayout.HelpBox(testResultText, MessageType.None);
                }
            }

            EditorGUILayout.EndScrollView();
        }

        private void RunTestOnSelection()
        {
            var obj = Selection.activeObject;
            var path = obj != null ? AssetDatabase.GetAssetPath(obj) : "";
            if (string.IsNullOrEmpty(path) || !AssetDatabase.IsValidFolder(path))
            {
                testResultText = "Projectウィンドウでフォルダを選択してください。";
                return;
            }
            var guids = AssetDatabase.FindAssets("", new[] { path });
            var assets = guids.Select(AssetDatabase.GUIDToAssetPath).Where(p => !AssetDatabase.IsValidFolder(p)).ToList();
            // 選んだフォルダを、インポート直後と同じ「Assets/フォルダ名/…」に見立てて名前を判定する。
            // 見立てないと、振り分け済みの親フォルダ名(03_Outfits等)が判定に混ざった(2026-12-16)
            var res = ImportAutoSorterClassifier.Classify(assets, Path.GetFileName(path), path);
            var scoreLine = string.Join(" / ", res.scores.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).Select(kv => $"{ImportAutoSorterSettings.GenreLabel(kv.Key)}:{kv.Value}"));
            testResultText = $"対象: {path}（{assets.Count}アセット）\n判定: {ImportAutoSorterSettings.GenreLabel(res.genre)}{(ImportAutoSorterSettings.GetRule(res.genre).enabled ? "" : "（設定でオフのため振り分けません）")}\n根拠: {res.reason}\nスコア: {(string.IsNullOrEmpty(scoreLine) ? "0" : scoreLine)}"
                + (res.warnings.Count > 0 ? "\n注意: " + string.Join(" / ", res.warnings) : "");
        }
    }

    internal static class ImportAutoSorterGui
    {
        // パスからフォルダのアセットを引く覚え書き。OnGUIのたびにIsValidFolder・LoadAssetAtPathを呼んでいた(2026-12-16)。
        // 消された物は取り直す。ドメインリロードで捨てる
        private static readonly Dictionary<string, DefaultAsset> folderAssetCache = new Dictionary<string, DefaultAsset>(StringComparer.Ordinal);
        static ImportAutoSorterGui() { AssemblyReloadEvents.beforeAssemblyReload += () => folderAssetCache.Clear(); }

        private static DefaultAsset FolderAssetOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (folderAssetCache.TryGetValue(path, out var cached) && (ReferenceEquals(cached, null) || cached != null)
                && (cached != null || !AssetDatabase.IsValidFolder(path)))
                return cached;
            var asset = AssetDatabase.IsValidFolder(path) ? AssetDatabase.LoadAssetAtPath<DefaultAsset>(path) : null;
            if (folderAssetCache.Count > 64) folderAssetCache.Clear();
            folderAssetCache[path] = asset;
            return asset;
        }

        /// <summary>
        /// フォルダ選択UI: パス手入力(TextField) + フォルダD&amp;D + 二重丸ピッカー(DefaultAsset ObjectField) + 参照ボタン。
        /// まだ存在しないフォルダパスもTextFieldでそのまま指定できる。
        /// </summary>
        internal static string DrawFolderSelector(string currentPath, bool showBrowseButton)
        {
            string path = currentPath ?? "";
            var folderAsset = FolderAssetOf(path);

            // パス欄(未作成フォルダも直接入力可。ここへのフォルダD&Dも受ける)
            var textRect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight, GUILayout.MinWidth(120), GUILayout.ExpandWidth(true));
            path = EditorGUI.TextField(textRect, path);
            HandleFolderDrop(textRect, ref path);

            // Unity標準のObjectField(ドラッグ＆ドロップと二重丸ボタンでの一覧選択に対応)
            EditorGUI.BeginChangeCheck();
            var picked = EditorGUILayout.ObjectField(folderAsset, typeof(DefaultAsset), false, GUILayout.Width(130)) as DefaultAsset;
            if (EditorGUI.EndChangeCheck())
            {
                if (picked != null)
                {
                    var pickedPath = AssetDatabase.GetAssetPath(picked);
                    if (AssetDatabase.IsValidFolder(pickedPath))
                    {
                        path = pickedPath;
                        GUI.changed = true;
                    }
                }
            }

            if (showBrowseButton && GUILayout.Button("参照…", GUILayout.Width(48)))
            {
                string initial = !string.IsNullOrEmpty(path) && AssetDatabase.IsValidFolder(path)
                    ? Path.GetFullPath(path)
                    : Application.dataPath;
                string abs = EditorUtility.OpenFolderPanel("移動先フォルダを選択", initial, "");
                if (!string.IsNullOrEmpty(abs))
                {
                    var proj = Path.GetFullPath(Application.dataPath).Replace('\\', '/').TrimEnd('/');
                    var selected = Path.GetFullPath(abs).Replace('\\', '/').TrimEnd('/');
                    if (selected.Equals(proj, StringComparison.OrdinalIgnoreCase)
                        || selected.StartsWith(proj + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        path = "Assets" + selected.Substring(proj.Length);
                        GUI.changed = true;
                    }
                    else
                    {
                        EditorUtility.DisplayDialog("Import Auto Sorter", "このプロジェクトの Assets 配下のフォルダを選んでください。", "OK");
                    }
                }
            }

            return path;
        }

        private static void HandleFolderDrop(Rect rect, ref string path)
        {
            var e = Event.current;
            if ((e.type != EventType.DragUpdated && e.type != EventType.DragPerform) || !rect.Contains(e.mousePosition)) return;
            foreach (var obj in DragAndDrop.objectReferences)
            {
                if (obj == null) continue;
                var p = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(p) && AssetDatabase.IsValidFolder(p))
                {
                    DragAndDrop.visualMode = DragAndDropVisualMode.Link;
                    if (e.type == EventType.DragPerform)
                    {
                        DragAndDrop.AcceptDrag();
                        path = p;
                        GUI.changed = true;
                    }
                    e.Use();
                    return;
                }
            }
        }
    }
}
