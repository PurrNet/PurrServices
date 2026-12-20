using System;
using System.IO;

namespace PurrNet.Services.Editor.Capture
{
    /// <summary>The Windows editor cannot open paths of 260 characters or more unless they start with <c>\\?\</c>.</summary>
    internal static class LongPath
    {
        const string Prefix = @"\\?\";
        const string SharePrefix = @"\\?\UNC\";
        const string Share = @"\\";

        // Windows refuses new folders from 248 characters; build sync adds at most 108 to the folders given to Of.
        const int MaxLength = 247 - 108;

        /// <summary>The file, or the folder in a form that still works for the files build sync puts in it.</summary>
        public static string Of(string path) =>
            Path.DirectorySeparatorChar != '\\' || Path.GetFullPath(path).Length <= MaxLength ? path : Extended(path);

        /// <summary>Moves a folder. Directory.Move refuses two paths when only one of them has the prefix.</summary>
        public static void Move(string source, string target)
        {
            if (IsExtended(source) != IsExtended(target))
            {
                source = Extended(source);
                target = Extended(target);
            }
            Directory.Move(source, target);
        }

        static bool IsExtended(string path) => path.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>The path with the prefix, however short it is.</summary>
        internal static string Extended(string path)
        {
            if (Path.DirectorySeparatorChar != '\\' || IsExtended(path))
                return path;
            string full = Path.GetFullPath(path).Replace('/', '\\');
            return full.StartsWith(Share, StringComparison.Ordinal)
                ? SharePrefix + full.Substring(Share.Length)
                : Prefix + full;
        }

        /// <summary>The text with the prefix taken off every path in it.</summary>
        public static string Plain(string text) => text.Replace(SharePrefix, Share).Replace(Prefix, "");
    }
}
