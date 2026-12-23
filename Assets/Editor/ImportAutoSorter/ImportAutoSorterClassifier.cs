using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ImportAutoSorter
{
    /// <summary>
    /// VRChat向けアセットの3層スコアリング自動判定エンジン。
    /// 第1層: 確定シグナル・安全ガード(VRCAvatarDescriptor / C#スクリプト・シェーダー / Unity特殊フォルダ)
    /// 第2層: 構造解析(SkinnedMeshRendererのウェイト先ボーン領域・PhysBone配置・MA部品・非3Dモデル構成)
    /// 第3層: 補助キーワード(パッケージ名・フォルダ名・Prefab名・Mesh名)
    /// </summary>
    internal static class ImportAutoSorterClassifier
    {
        [Serializable]
        internal class ClassifyResult
        {
            public AssetGenre genre = AssetGenre.Other;
            public string reason = "";
            public readonly Dictionary<AssetGenre, int> scores = new Dictionary<AssetGenre, int>();
            public List<string> warnings = new List<string>();
            public bool hasScriptsOrShaders;
            public bool hasSpecialRootFolder;
            public string matchedBodyFolder;          // マテリアル別パッケージ等で検出した対応する本体フォルダ
            public string matchedBodyRoot;            // 本体フォルダが属する設定振り分け先ルート
            public string matchedBodyRel;             // 設定ルートからの相対パス（合流先の位置合わせ用）
            public AssetGenre matchedBodyGenre;
            public string matchedPriorMaterialFolder; // 本体インポート時に検出した、先に振り分け済みのマテリアルフォルダ
            public string matchedPriorMaterialRel;    // 振り分け先ルートからの相対フォルダパス（合流先の位置合わせ用）
        }

        private static readonly string[] HeadBoneTokens =
        {
            "head", "hair", "bang", "twin", "pony", "ahoge", "kami", "neck", "ear", "braid", "tail_hair",
        };

        // 親が頭部・髪系の場合のみ頭部ボーンとして扱う位置系トークン（スカートの Front/Side/Back 誤判定を防ぐ）
        private static readonly string[] PositionalHairTokens =
        {
            "front", "side", "back",
        };

        private static readonly string[] BodyLimbBoneTokens =
        {
            "hips", "spine", "chest", "upperchest", "shoulder", "upperarm", "lowerarm", "arm", "hand",
            "upperleg", "lowerleg", "leg", "foot", "toe", "breast", "boob", "skirt", "thigh", "calf", "pelvis", "waist",
        };

        private static readonly string[] LimbOnlyTokens =
        {
            "shoulder", "upperarm", "lowerarm", "upperleg", "lowerleg", "foot", "toe", "thigh", "calf", "hand",
        };

        private static readonly string[] OutfitShapeTokens =
        {
            "shrink", "breast", "chest", "waist", "hip", "body", "flat", "small", "big", "bust",
        };

        private static readonly string[] HairKeywords =
        {
            "hair", "kami", "髪", "ヘア", "ツインテ", "ポニテ", "ボブ", "ショート", "ロング", "ウルフ", "三つ編み", "お団子", "bangs", "ahoge",
        };

        private static readonly string[] OutfitKeywords =
        {
            "outfit", "cloth", "costume", "dress", "wear", "uniform", "suit", "skirt", "pants", "shoes", "boots", "socks",
            "swimsuit", "hoodie", "jacket", "coat", "shirt", "kimono", "yukata", "bikini", "lingerie", "maid",
            "衣装", "服", "制服", "ドレス", "パーカー", "水着", "靴", "着物", "浴衣", "メイド", "ジャケット", "スカート",
        };

        private static readonly string[] AccessoryKeywords =
        {
            "acc", "accessory", "glasses", "hat", "cap", "ear", "earring", "tail", "wing", "ring", "choker", "necklace", "bag",
            "weapon", "ribbon", "pierce", "horn", "halo", "mask", "watch", "glove",
            "メガネ", "眼鏡", "帽子", "耳", "尻尾", "羽", "翼", "ピアス", "イヤリング", "リボン", "小物", "アクセ", "角", "首輪", "ネックレス",
        };

        private static readonly string[] TextureKeywords =
        {
            "texture", "tex", "eye", "skin", "makeup", "nail", "matcap", "テクスチャ", "アイテクスチャ", "肌", "メイク", "瞳", "ネイル",
        };

        private static readonly string[] AnimKeywords =
        {
            "anim", "animation", "pose", "emote", "dance", "expression", "face", "afk", "表情", "ポーズ", "ダンス", "エモート",
        };

        internal static ClassifyResult Classify(IEnumerable<string> rawPaths, string packageName = "", string corpusRoot = null)
        {
            var result = new ClassifyResult();
            foreach (AssetGenre g in Enum.GetValues(typeof(AssetGenre))) result.scores[g] = 0;

            var paths = rawPaths
                .Where(p => !string.IsNullOrEmpty(p) && p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var reasons = new Dictionary<AssetGenre, List<string>>();
            foreach (AssetGenre g in Enum.GetValues(typeof(AssetGenre))) reasons[g] = new List<string>();

            void AddScore(AssetGenre g, int pts, string why)
            {
                result.scores[g] += pts;
                if (!string.IsNullOrEmpty(why) && !reasons[g].Contains(why)) reasons[g].Add(why);
            }

            // ファイル種別カウント
            int prefabCount = 0, fbxCount = 0, animCount = 0, ctrlCount = 0, matCount = 0, texCount = 0;
            int scriptCount = 0, shaderCount = 0;
            var prefabPaths = new List<string>();
            var fbxPaths = new List<string>();

            foreach (var p in paths)
            {
                if (ImportAutoSorterWatcher.IsProtectedRoot(p))
                    result.hasSpecialRootFolder = true;
                if (p.IndexOf("/Resources/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (!result.warnings.Contains("Resourcesフォルダを含むため、移動するとスクリプトからの読み込みに影響する可能性があります。"))
                        result.warnings.Add("Resourcesフォルダを含むため、移動するとスクリプトからの読み込みに影響する可能性があります。");
                }

                string ext = Path.GetExtension(p).ToLowerInvariant();
                switch (ext)
                {
                    case ".prefab": prefabCount++; prefabPaths.Add(p); break;
                    case ".fbx": case ".obj": case ".blend": fbxCount++; fbxPaths.Add(p); break;
                    case ".anim": animCount++; break;
                    case ".controller": case ".overridecontroller": ctrlCount++; break;
                    case ".mat": matCount++; break;
                    case ".png": case ".jpg": case ".jpeg": case ".tga": case ".psd": case ".exr": case ".tif": texCount++; break;
                    case ".cs": case ".dll": case ".asmdef": case ".asmref": scriptCount++; break;
                    case ".shader": case ".hlsl": case ".cginc": case ".shadergraph": shaderCount++; break;
                }
            }

            // ---------- 第1層: 確定シグナル・安全ガード ----------
            bool hasDescriptor = false;
            int humanoidFbxCount = 0;

            // Prefabの構造解析集計
            int totalSmr = 0, totalMr = 0;
            int bodyLimbBones = 0, limbOnlyBones = 0, headBones = 0;
            int headPhysBones = 0;
            bool hasMaMergeArmature = false;
            bool hasMaBoneProxyHead = false;
            bool hasMaBoneProxyOther = false;
            bool hasOutfitBlendShape = false;
            bool hasFaceVisemeShape = false;
            int gimmickCompCount = 0;

            // サブフォルダ間で分散させつつ、本体らしきパスを優先して最大16件の代表Prefabを選ぶ
            var sampledPrefabs = SelectRepresentativePrefabs(prefabPaths, packageName, 16);

            foreach (var pp in sampledPrefabs)
            {
                var go = AssetDatabase.LoadAssetAtPath<GameObject>(pp);
                if (go == null) continue;

                var allComps = go.GetComponentsInChildren<Component>(true);
                foreach (var c in allComps)
                {
                    if (c == null) continue;
                    string typeName = c.GetType().Name;
                    if (typeName == "VRCAvatarDescriptor")
                    {
                        hasDescriptor = true;
                        break;
                    }
                    else if (typeName == "ModularAvatarMergeArmature")
                    {
                        hasMaMergeArmature = true;
                    }
                    else if (typeName == "ModularAvatarBoneProxy")
                    {
                        using (var so = new SerializedObject(c))
                        {
                            var boneProp = so.FindProperty("boneReference");
                            string boneName = boneProp != null && boneProp.propertyType == SerializedPropertyType.Enum
                                && boneProp.enumValueIndex >= 0 && boneProp.enumValueIndex < boneProp.enumNames.Length
                                ? boneProp.enumNames[boneProp.enumValueIndex] : "";
                            if (string.Equals(boneName, "Head", StringComparison.OrdinalIgnoreCase)) hasMaBoneProxyHead = true;
                            else if (!string.IsNullOrEmpty(boneName)
                                && !string.Equals(boneName, "LastBone", StringComparison.OrdinalIgnoreCase)
                                && !string.Equals(boneName, "None", StringComparison.OrdinalIgnoreCase))
                                hasMaBoneProxyOther = true;
                        }
                    }
                    else if (typeName == "VRCPhysBone")
                    {
                        if (IsUnderHeadOrHair(c.transform)) headPhysBones++;
                    }
                    else if (typeName == "VRCContactSender" || typeName == "VRCContactReceiver"
                        || c is ParticleSystem || c is Light || c is AudioSource || c is TrailRenderer || c is LineRenderer)
                    {
                        gimmickCompCount++;
                    }
                }

                // VRCAvatarDescriptor が見つかった時点で第2層の構造解析はスキップされるため、残りのPrefab/FBX読込みを打ち切る
                if (hasDescriptor) break;

                AccumulateMeshInfo(go, ref totalSmr, ref totalMr, ref bodyLimbBones, ref limbOnlyBones, ref headBones, ref hasFaceVisemeShape, ref hasOutfitBlendShape);
            }

            if (!hasDescriptor)
            {
                foreach (var fp in fbxPaths.Take(12))
                {
                    var importer = AssetImporter.GetAtPath(fp) as ModelImporter;
                    if (importer != null && importer.animationType == ModelImporterAnimationType.Human)
                        humanoidFbxCount++;

                    // Prefabが無いパッケージ向けにFBXからもボーン・メッシュ・BlendShapeを補助収集
                    if (prefabPaths.Count == 0)
                    {
                        var go = AssetDatabase.LoadAssetAtPath<GameObject>(fp);
                        if (go == null) continue;
                        AccumulateMeshInfo(go, ref totalSmr, ref totalMr, ref bodyLimbBones, ref limbOnlyBones, ref headBones, ref hasFaceVisemeShape, ref hasOutfitBlendShape);
                    }
                }
            }

            if (hasDescriptor)
                AddScore(AssetGenre.Avatar, 120, "VRCAvatarDescriptor を検出");
            else if (humanoidFbxCount > 0 && hasFaceVisemeShape && bodyLimbBones >= 5)
                AddScore(AssetGenre.Avatar, 80, "Humanoid FBX と顔BlendShapeを検出");

            if (scriptCount > 0 || shaderCount > 0)
            {
                result.hasScriptsOrShaders = true;
                AddScore(AssetGenre.ToolShader, 95, scriptCount > 0 ? $"C#スクリプト等を {scriptCount}件検出" : $"シェーダーを {shaderCount}件検出");
                if (hasDescriptor)
                    result.warnings.Add("アバター内にスクリプトまたはシェーダーが同梱されています。移動すると一部ギミックが動かなくなる可能性があります。");
                else
                    result.warnings.Add("スクリプト・シェーダーが含まれるため、移動しないことをおすすめします。");
            }

            if (result.hasSpecialRootFolder)
                result.warnings.Add("Unity の特殊フォルダ（Plugins / Gizmos / StreamingAssets / Editor 等）を含むため、該当フォルダは移動できません。");

            // ---------- 第2層: 構造解析スコア ----------
            if (!hasDescriptor)
            {
                // 衣装 vs 髪型 vs 頭部アクセサリー: ウェイト先ボーンの頭部比率と本数で判定
                // (BOOTHの髪型Prefabは対応アバターのArmature全体を含むことが多いため、絶対数ではなく比率で判定する)
                if (totalSmr > 0)
                {
                    int totalClassifiedBones = headBones + bodyLimbBones;
                    float headRatio = totalClassifiedBones > 0 ? (float)headBones / totalClassifiedBones : 0f;
                    float headBonesPerSmr = (float)headBones / Mathf.Max(1, totalSmr);

                    if (headRatio >= 0.65f && (headBonesPerSmr >= 15f || headPhysBones >= 3))
                    {
                        AddScore(AssetGenre.Hair, 70, $"頭部系ボーン比率が高いスキンメッシュ（頭部 {headRatio:P0}・PhysBone {headPhysBones}）");
                        if (headPhysBones >= 3) AddScore(AssetGenre.Hair, 20, $"Head配下にVRCPhysBoneを {headPhysBones}個検出");
                        if (hasMaBoneProxyHead) AddScore(AssetGenre.Hair, 15, "Head向けBoneProxyを検出");
                    }
                    else if (headRatio >= 0.65f && headBonesPerSmr < 15f && headPhysBones <= 2)
                    {
                        AddScore(AssetGenre.Accessory, 60, $"頭部装着の少数ボーン小物（頭部系 {headBones}本・SkinnedMesh {totalSmr}）");
                    }
                    else if (bodyLimbBones >= 3 || limbOnlyBones >= 2)
                    {
                        AddScore(AssetGenre.Outfit, 65, $"体幹・四肢ボーン中心のスキンメッシュ（体幹/四肢 {1f - headRatio:P0}）");
                        if (hasMaMergeArmature) AddScore(AssetGenre.Outfit, 20, "ModularAvatarMergeArmature を検出");
                        if (hasOutfitBlendShape) AddScore(AssetGenre.Outfit, 15, "体型調整系BlendShapeを検出");
                    }
                    else if (bodyLimbBones > 0)
                    {
                        AddScore(AssetGenre.Outfit, 40, $"体幹ボーンを含むスキンメッシュを検出（{bodyLimbBones}本）");
                    }
                }

                // アクセサリー・小物
                if (totalSmr == 0 && totalMr > 0)
                    AddScore(AssetGenre.Accessory, 55, "非スキンメッシュ（MeshRenderer）のみで構成");
                if (hasMaBoneProxyOther)
                    AddScore(AssetGenre.Accessory, 35, "Head以外へのModularAvatarBoneProxyを検出");
                if (hasMaBoneProxyHead && headPhysBones <= 2 && totalSmr == 0)
                    AddScore(AssetGenre.Accessory, 30, "Head装着の非スキン小物を検出");

                // テクスチャ・マテリアル改変（3Dモデル無し）
                if (prefabCount == 0 && fbxCount == 0 && (texCount > 0 || matCount > 0) && animCount == 0 && ctrlCount == 0)
                    AddScore(AssetGenre.TextureMaterial, 75, $"3Dモデルを含まずテクスチャ/マテリアル主体（画像 {texCount}・マテリアル {matCount}）");

                // アニメーション・表情・ポーズ（3Dモデル無し）
                if (prefabCount == 0 && fbxCount == 0 && (animCount > 0 || ctrlCount > 0))
                    AddScore(AssetGenre.Animation, 75, $"3Dモデルを含まずアニメーション主体（Clip{animCount}・Controller{ctrlCount}）");

                // ギミック（体幹スキンメッシュ無し＋ギミック系コンポーネント多数）
                if (bodyLimbBones == 0 && gimmickCompCount >= 3 && headPhysBones < 3)
                    AddScore(AssetGenre.ToolShader, 55, $"ギミック系コンポーネント（Contact/Particle/Light等）を {gimmickCompCount}個検出");
            }

            // ---------- 第3層: 補助キーワード（タイブレーク加点） ----------
            string nameCorpus = BuildNameCorpus(paths, packageName, corpusRoot);
            if (ContainsAny(nameCorpus, HairKeywords)) AddScore(AssetGenre.Hair, 22, "名前に髪型系キーワードを検出");
            if (ContainsAny(nameCorpus, OutfitKeywords)) AddScore(AssetGenre.Outfit, 20, "名前に衣装系キーワードを検出");
            if (ContainsAny(nameCorpus, AccessoryKeywords)) AddScore(AssetGenre.Accessory, 20, "名前にアクセサリー系キーワードを検出");
            if (ContainsAny(nameCorpus, TextureKeywords) && prefabCount == 0 && fbxCount == 0) AddScore(AssetGenre.TextureMaterial, 20, "名前にテクスチャ系キーワードを検出");
            if (ContainsAny(nameCorpus, AnimKeywords) && prefabCount == 0 && fbxCount == 0) AddScore(AssetGenre.Animation, 20, "名前にアニメーション系キーワードを検出");

            // 最高スコアのジャンルを選ぶ（同点時は enum 定義順）。設定でオフのジャンルも候補に残し、
            // オフのジャンルと判定した場合は呼び出し側で振り分けを行わない（別ジャンルへの誤判定を防ぐ）
            AssetGenre best = AssetGenre.Other;
            int bestScore = 0;
            foreach (AssetGenre g in Enum.GetValues(typeof(AssetGenre)))
            {
                if (g == AssetGenre.Other) continue;
                int s = result.scores[g];
                if (s > bestScore)
                {
                    bestScore = s;
                    best = g;
                }
            }

            result.genre = bestScore >= 20 ? best : AssetGenre.Other;
            result.reason = reasons[result.genre].Count > 0
                ? string.Join(" / ", reasons[result.genre].Take(2))
                : "明確な特徴が見つからないため「その他」と判定";

            // マテリアル・テクスチャのみ別パッケージの場合、衣装・髪型・アバター等の振り分け先に同名の本体フォルダが無いか探す
            if (result.genre == AssetGenre.TextureMaterial || result.genre == AssetGenre.Other)
            {
                if (TryFindMatchingBodyFolder(paths, out var bodyFolder, out var bodyRoot, out var bodyRel, out var bodyGenre))
                {
                    result.matchedBodyFolder = bodyFolder;
                    result.matchedBodyRoot = bodyRoot;
                    result.matchedBodyRel = bodyRel;
                    result.matchedBodyGenre = bodyGenre;
                    result.reason += $" / 本体フォルダ（{ImportAutoSorterSettings.GenreLabel(bodyGenre)}）を検出";
                }
            }
            // 本体（衣装・髪型・アバター・アクセ）を後からインポートした場合、先にテクスチャ・マテリアル側へ振り分けた同名フォルダが無いか探す
            else if (result.genre == AssetGenre.Outfit || result.genre == AssetGenre.Hair || result.genre == AssetGenre.Avatar || result.genre == AssetGenre.Accessory)
            {
                if (TryFindMatchingPriorMaterialFolder(paths, out var priorMatFolder, out var priorMatRel))
                {
                    result.matchedPriorMaterialFolder = priorMatFolder;
                    result.matchedPriorMaterialRel = priorMatRel;
                    result.reason += " / 先行マテリアルフォルダを検出";
                }
            }
            return result;
        }

        internal static readonly HashSet<string> GenericFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Textures", "Texture", "Tex", "Materials", "Material", "Mat", "Prefabs", "Prefab",
            "Animations", "Animation", "Anim", "Meshes", "Mesh", "Models", "Model", "FBX",
            "Shaders", "Shader", "Audio", "Sound", "Icons", "Icon", "Editor", "Scripts", "Resources", "Common", "Shared",
            "Body", "Face", "Demo", "Sample", "Scene", "Scenes", "Docs", "Documentation", "Data", "Base", "Preset",
        };

        private static readonly HashSet<string> AllowedMaterialFolderExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mat", ".png", ".jpg", ".jpeg", ".tga", ".psd", ".exr", ".tif", ".tiff", ".bmp", ".webp",
            ".txt", ".md", ".pdf", ".json",
        };

        private static readonly HashSet<string> MaterialOrTextureExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mat", ".png", ".jpg", ".jpeg", ".tga", ".psd", ".exr", ".tif", ".tiff", ".bmp", ".webp",
        };

        private static void ExtractRelativeFolderCandidates(List<string> paths, out List<string> twoLevel, out List<string> oneLevel)
        {
            twoLevel = new List<string>();
            oneLevel = new List<string>();
            foreach (var p in paths)
            {
                var parts = p.Split('/');
                if (parts.Length >= 4 && !GenericFolderNames.Contains(parts[1]) && !GenericFolderNames.Contains(parts[2]))
                {
                    string two = parts[1] + "/" + parts[2];
                    if (!twoLevel.Contains(two, StringComparer.OrdinalIgnoreCase)) twoLevel.Add(two);
                }
                if (parts.Length >= 3 && !GenericFolderNames.Contains(parts[1]))
                {
                    string one = parts[1];
                    if (!oneLevel.Contains(one, StringComparer.OrdinalIgnoreCase)) oneLevel.Add(one);
                }
            }
        }

        // インポートされたパス内のフォルダ名(例: "ShopName/OutfitName" や "OutfitName")が、
        // すでに衣装・髪型・アバター・アクセの振り分け先フォルダ配下に存在するか検索する。
        // 2階層候補がある場合は全ジャンル横断で2階層一致のみ検索し、別商品・別ジャンルへの誤合流を防ぐ。
        private static bool TryFindMatchingBodyFolder(List<string> paths, out string matchedFolder, out string matchedRoot, out string matchedRel, out AssetGenre matchedGenre)
        {
            matchedFolder = null;
            matchedRoot = null;
            matchedRel = null;
            matchedGenre = AssetGenre.Other;

            ExtractRelativeFolderCandidates(paths, out var twoLevel, out var oneLevel);
            var relCandidates = twoLevel.Count > 0 ? twoLevel : oneLevel;
            if (relCandidates.Count == 0) return false;

            var searchGenres = new[] { AssetGenre.Outfit, AssetGenre.Hair, AssetGenre.Avatar, AssetGenre.Accessory };
            foreach (var rel in relCandidates)
            {
                foreach (var g in searchGenres)
                {
                    var rule = ImportAutoSorterSettings.GetRule(g);
                    if (!rule.enabled || string.IsNullOrEmpty(rule.targetFolder)) continue;
                    var root = ImportAutoSorterWatcher.NormalizeAssetPath(rule.targetFolder);
                    if (string.IsNullOrEmpty(root) || root.Equals("Assets", StringComparison.OrdinalIgnoreCase) || !AssetDatabase.IsValidFolder(root)) continue;

                    string candidate = $"{root}/{rel}";
                    if (!AssetDatabase.IsValidFolder(candidate)) continue;
                    if (ImportAutoSorterWatcher.HasReparsePointInPath(candidate)) continue;
                    // 1階層フォールバック時は直下に個別商品サブフォルダを抱えるショップ親フォルダを除外する
                    if (twoLevel.Count == 0 && HasNonGenericSubdirectory(candidate)) continue;
                    matchedFolder = candidate;
                    matchedRoot = root;
                    matchedRel = rel;
                    matchedGenre = g;
                    return true;
                }
            }
            return false;
        }

        // 本体インポート時に、テクスチャ・マテリアル振り分け先へ先に移動済みの同名マテリアル専用フォルダが無いか検索する
        private static bool TryFindMatchingPriorMaterialFolder(List<string> paths, out string matchedFolder, out string matchedRel)
        {
            matchedFolder = null;
            matchedRel = null;

            var matRule = ImportAutoSorterSettings.GetRule(AssetGenre.TextureMaterial);
            if (!matRule.enabled || string.IsNullOrEmpty(matRule.targetFolder)) return false;
            var root = ImportAutoSorterWatcher.NormalizeAssetPath(matRule.targetFolder);
            if (string.IsNullOrEmpty(root) || root.Equals("Assets", StringComparison.OrdinalIgnoreCase) || !AssetDatabase.IsValidFolder(root)) return false;

            ExtractRelativeFolderCandidates(paths, out var twoLevel, out var oneLevel);
            // 2階層候補（ショップ名/商品名等）がある場合は1階層一致へのフォールバックを禁止し、別商品の巻き込みを防ぐ
            var relCandidates = twoLevel.Count > 0 ? twoLevel : oneLevel;
            if (relCandidates.Count == 0) return false;

            bool isOneLevelOnly = twoLevel.Count == 0;
            foreach (var rel in relCandidates)
            {
                string candidate = $"{root}/{rel}";
                if (!AssetDatabase.IsValidFolder(candidate)) continue;
                // 今回のインポート対象自身またはその親子であれば除外する
                if (paths.Any(p => ImportAutoSorterWatcher.Overlaps(p, candidate)))
                    continue;
                // 1階層一致の場合、直下に別商品とみられる非汎用サブフォルダがあれば巻き込み防止のため除外する
                if (isOneLevelOnly && HasNonGenericSubdirectory(candidate)) continue;
                // 許可拡張子のみで構成されたマテリアル・テクスチャ専用フォルダのみを対象とする
                if (!IsMaterialOrTextureOnlyFolder(candidate)) continue;

                matchedFolder = candidate;
                matchedRel = rel;
                return true;
            }
            return false;
        }

        internal static bool HasNonGenericSubdirectory(string folderPath)
        {
            try
            {
                foreach (var sub in Directory.GetDirectories(folderPath))
                {
                    var leaf = Path.GetFileName(sub);
                    if (ImportAutoSorterWatcher.IsUnityIgnoredEntry(leaf)) continue;
                    if (!GenericFolderNames.Contains(leaf)) return true;
                }
            }
            catch
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// 指定フォルダ配下がマテリアル・テクスチャ・ドキュメント系の許可拡張子のみで構成され、
        /// かつマテリアルまたはテクスチャが 1 件以上含まれるかを判定する。
        /// </summary>
        internal static bool IsMaterialOrTextureOnlyFolder(string folderPath, int maxFiles = 500)
        {
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)) return false;
            if (ImportAutoSorterWatcher.IsReparsePoint(folderPath)) return false;
            int matOrTexCount = 0;
            int scannedFiles = 0;
            try
            {
                var stack = new Stack<string>();
                stack.Push(folderPath);
                while (stack.Count > 0)
                {
                    var dir = stack.Pop();
                    foreach (var sub in Directory.GetDirectories(dir))
                    {
                        var leaf = Path.GetFileName(sub);
                        if (ImportAutoSorterWatcher.IsUnityIgnoredEntry(leaf)) continue;
                        if (ImportAutoSorterWatcher.IsReparsePoint(sub)) return false;
                        stack.Push(sub);
                    }
                    foreach (var file in Directory.GetFiles(dir))
                    {
                        if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                        var leaf = Path.GetFileName(file);
                        if (ImportAutoSorterWatcher.IsUnityIgnoredEntry(leaf)) continue;
                        var norm = file.Replace('\\', '/');
                        if (++scannedFiles > maxFiles) return false;
                        string ext = Path.GetExtension(norm).ToLowerInvariant();
                        if (!AllowedMaterialFolderExtensions.Contains(ext))
                            return false;
                        if (MaterialOrTextureExtensions.Contains(ext))
                            matOrTexCount++;
                    }
                }
            }
            catch
            {
                return false;
            }
            return matOrTexCount > 0;
        }

        // 複数サブフォルダにまたがるパッケージで本体Prefabを取りこぼさないよう、
        // パッケージ名や本体系キーワードを含むパスを優先しつつフォルダ単位のラウンドロビンで代表サンプルを選ぶ
        private static List<string> SelectRepresentativePrefabs(List<string> prefabPaths, string packageName, int limit)
        {
            if (prefabPaths.Count <= limit) return prefabPaths;

            string pkgToken = string.IsNullOrEmpty(packageName) ? "" : Path.GetFileNameWithoutExtension(packageName).ToLowerInvariant();
            int Priority(string p)
            {
                string low = p.ToLowerInvariant();
                if (!string.IsNullOrEmpty(pkgToken) && pkgToken.Length >= 3 && low.Contains(pkgToken)) return 0;
                if (low.Contains("avatar") || low.Contains("body") || low.Contains("main") || low.Contains("/prefab")) return 1;
                return 2;
            }

            var groups = prefabPaths
                .GroupBy(p => Path.GetDirectoryName(p)?.Replace('\\', '/') ?? "Assets", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(Priority).ThenBy(p => p.Length).ToList())
                .OrderBy(g => Priority(g[0]))
                .ThenBy(g => g[0].Count(ch => ch == '/'))
                .ToList();

            var selected = new List<string>(limit);
            int round = 0;
            while (selected.Count < limit)
            {
                bool addedAny = false;
                foreach (var g in groups)
                {
                    if (round < g.Count)
                    {
                        selected.Add(g[round]);
                        addedAny = true;
                        if (selected.Count >= limit) break;
                    }
                }
                if (!addedAny) break;
                round++;
            }
            return selected;
        }

        private static void AccumulateMeshInfo(
            GameObject go,
            ref int totalSmr,
            ref int totalMr,
            ref int bodyLimbBones,
            ref int limbOnlyBones,
            ref int headBones,
            ref bool hasFaceVisemeShape,
            ref bool hasOutfitBlendShape)
        {
            foreach (var smr in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                totalSmr++;
                if (smr.bones != null)
                {
                    foreach (var b in smr.bones)
                    {
                        if (b == null) continue;
                        string bn = BoneNameForMatch(b.name);
                        if (ContainsAny(bn, LimbOnlyTokens)) { limbOnlyBones++; bodyLimbBones++; }
                        else if (ContainsAny(bn, BodyLimbBoneTokens)) bodyLimbBones++;
                        else if (IsHeadOrHairBone(b, bn)) headBones++;
                    }
                }
                if (smr.sharedMesh != null)
                {
                    int bsc = smr.sharedMesh.blendShapeCount;
                    for (int i = 0; i < bsc; i++)
                    {
                        string sname = smr.sharedMesh.GetBlendShapeName(i).ToLowerInvariant();
                        if (sname.Contains("vrc.v_") || sname.Contains("v_aa") || sname.Contains("blink")) hasFaceVisemeShape = true;
                        if (ContainsAny(sname, OutfitShapeTokens)) hasOutfitBlendShape = true;
                    }
                }
            }
            totalMr += go.GetComponentsInChildren<MeshRenderer>(true).Length;
        }

        private static bool IsHeadOrHairBone(Transform t, string lowerName)
        {
            if (IsUnderHeadOrHair(t)) return true;
            if (ContainsAny(lowerName, HeadBoneTokens)) return true;
            if (ContainsAny(lowerName, PositionalHairTokens) && t != null && IsUnderHeadOrHair(t.parent)) return true;
            return false;
        }

        private static bool IsUnderHeadOrHair(Transform t)
        {
            for (var cur = t; cur != null; cur = cur.parent)
            {
                string n = BoneNameForMatch(cur.name);
                if (ContainsAny(n, HeadBoneTokens)) return true;
                if (ContainsAny(n, BodyLimbBoneTokens)) return false;
            }
            return false;
        }

        // corpusRoot: 判定テストで選んだフォルダ。その中のパスを「Assets/フォルダ名/…」(インポート直後と同じ形)に見立てる
        private static string BuildNameCorpus(List<string> paths, string packageName, string corpusRoot = null)
        {
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(packageName)) tokens.Add(packageName);
            string root = string.IsNullOrEmpty(corpusRoot) ? null : corpusRoot.Replace('\\', '/').TrimEnd('/');
            string rootLeaf = root != null ? Path.GetFileName(root) : null;
            foreach (var raw in paths.Take(80))
            {
                var p = root != null && raw.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
                    ? "Assets/" + rootLeaf + raw.Substring(root.Length)
                    : raw;
                var parts = p.Split('/');
                if (parts.Length >= 2) tokens.Add(parts[1]);
                if (parts.Length >= 3) tokens.Add(parts[2]);
                string ext = Path.GetExtension(p).ToLowerInvariant();
                if (ext == ".prefab" || ext == ".fbx") tokens.Add(Path.GetFileNameWithoutExtension(p));
            }
            return string.Join(" ", tokens).ToLowerInvariant();
        }

        // 短い英単語は、語の頭(前が英字でない所)で始まる時だけ当てる。単純な部分一致だと
        // ear が wear・forearm に、ring が spring に、hat が chat に当たっていた(2026-12-16)
        private static readonly HashSet<string> WordStartOnlyKeywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "acc", "hat", "cap", "ear", "ring", "tex", "eye", "bag",
        };

        private static bool ContainsAny(string text, string[] keywords)
        {
            foreach (var k in keywords)
            {
                if (WordStartOnlyKeywords.Contains(k) ? ContainsAtWordStart(text, k) : text.Contains(k)) return true;
            }
            return false;
        }

        private static bool ContainsAtWordStart(string text, string word)
        {
            for (int i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + 1, StringComparison.Ordinal))
            {
                if (i == 0) return true;
                char prev = text[i - 1];
                if (!(prev >= 'a' && prev <= 'z') && !(prev >= 'A' && prev <= 'Z')) return true;
            }
            return false;
        }

        // ボーンの名前を比べる形にする。Armature(ルート)は arm の部分一致で腕のボーンと数えられていたので除く。
        // LeftArm のように語の頭でない arm もあるので、arm 自体は部分一致のまま
        private static string BoneNameForMatch(string name) =>
            string.IsNullOrEmpty(name) ? "" : name.ToLowerInvariant().Replace("armature", "");
    }
}
