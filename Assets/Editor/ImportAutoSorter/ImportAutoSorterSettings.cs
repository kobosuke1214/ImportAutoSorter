using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ImportAutoSorter
{
    public enum AssetGenre
    {
        Avatar,
        Hair,
        Outfit,
        Accessory,
        TextureMaterial,
        Animation,
        ToolShader,
        Other,
    }

    [Serializable]
    public class GenreRule
    {
        public AssetGenre genre;
        public bool enabled = true;
        public string targetFolder = "Assets";
        public bool skipMoveByDefault;
    }

    [Serializable]
    public class SorterSettingsData
    {
        public bool enabled = true;
        public bool wrapLooseRootFiles = true;
        public bool skipOnUpdateImport = true;
        public List<string> excludedFolders = new List<string> { "Assets/Editor", "Assets/Plugins", "Assets/Resources" };
        public List<GenreRule> rules = new List<GenreRule>();
    }

    /// <summary>
    /// インポート自動振り分けツールの設定を ProjectSettings/ImportAutoSorterSettings.json に保存・管理する。
    /// </summary>
    internal static class ImportAutoSorterSettings
    {
        private const string SettingsPath = "ProjectSettings/ImportAutoSorterSettings.json";
        private static SorterSettingsData cached;

        internal static SorterSettingsData Data
        {
            get
            {
                if (cached == null) Load();
                return cached;
            }
        }

        internal static string GenreLabel(AssetGenre genre)
        {
            switch (genre)
            {
                case AssetGenre.Avatar: return "アバター";
                case AssetGenre.Hair: return "髪型";
                case AssetGenre.Outfit: return "衣装";
                case AssetGenre.Accessory: return "アクセサリー・小物";
                case AssetGenre.TextureMaterial: return "テクスチャ・マテリアル";
                case AssetGenre.Animation: return "アニメーション・表情";
                case AssetGenre.ToolShader: return "ギミック・ツール・シェーダー";
                default: return "その他";
            }
        }

        internal static GenreRule GetRule(AssetGenre genre)
        {
            var rule = Data.rules.FirstOrDefault(r => r.genre == genre);
            if (rule != null) return rule;
            rule = DefaultRule(genre);
            Data.rules.Add(rule);
            return rule;
        }

        internal static void Load()
        {
            if (File.Exists(SettingsPath))
            {
                try
                {
                    var json = File.ReadAllText(SettingsPath, System.Text.Encoding.UTF8);
                    cached = JsonUtility.FromJson<SorterSettingsData>(json);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ImportAutoSorter] 設定の読み込みに失敗したため既定値を使います: {ex.Message}");
                    cached = null;
                }
            }
            if (cached == null) cached = CreateDefault();
            EnsureAllGenresPresent(cached);
        }

        internal static void Save()
        {
            if (cached == null) return;
            try
            {
                var dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var tmp = SettingsPath + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(cached, true), new System.Text.UTF8Encoding(false));
                if (File.Exists(SettingsPath)) File.Replace(tmp, SettingsPath, null);
                else File.Move(tmp, SettingsPath);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ImportAutoSorter] 設定の保存に失敗しました: {ex.Message}");
            }
        }

        internal static void ResetToDefaults()
        {
            cached = CreateDefault();
            Save();
        }

        private static SorterSettingsData CreateDefault()
        {
            var data = new SorterSettingsData();
            foreach (AssetGenre g in Enum.GetValues(typeof(AssetGenre)))
                data.rules.Add(DefaultRule(g));
            return data;
        }

        private static void EnsureAllGenresPresent(SorterSettingsData data)
        {
            if (data.rules == null) data.rules = new List<GenreRule>();
            if (data.excludedFolders == null) data.excludedFolders = new List<string>();
            foreach (AssetGenre g in Enum.GetValues(typeof(AssetGenre)))
            {
                if (!data.rules.Any(r => r.genre == g)) data.rules.Add(DefaultRule(g));
            }
        }

        private static GenreRule DefaultRule(AssetGenre g)
        {
            switch (g)
            {
                case AssetGenre.Avatar: return new GenreRule { genre = g, enabled = true, targetFolder = "Assets/01_Avatars" };
                case AssetGenre.Hair: return new GenreRule { genre = g, enabled = true, targetFolder = "Assets/02_Hair" };
                case AssetGenre.Outfit: return new GenreRule { genre = g, enabled = true, targetFolder = "Assets/03_Outfits" };
                case AssetGenre.Accessory: return new GenreRule { genre = g, enabled = true, targetFolder = "Assets/04_Accessories" };
                case AssetGenre.TextureMaterial: return new GenreRule { genre = g, enabled = true, targetFolder = "Assets/05_Textures" };
                case AssetGenre.Animation: return new GenreRule { genre = g, enabled = true, targetFolder = "Assets/06_Animations" };
                // 振り分け非推奨のジャンルは既定でオフ（この判定になったパッケージは確認画面を出さず元の場所に残す）
                case AssetGenre.ToolShader: return new GenreRule { genre = g, enabled = false, targetFolder = "Assets/07_Tools", skipMoveByDefault = true };
                default: return new GenreRule { genre = g, enabled = false, targetFolder = "Assets/99_Other", skipMoveByDefault = true };
            }
        }
    }
}
