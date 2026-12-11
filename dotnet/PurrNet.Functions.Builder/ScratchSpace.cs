using System.IO;

namespace PurrNet.Functions.Builder
{
    /// <summary>
    /// The builder's writable directory (<c>/tmp</c> on Lambda). Lambda starts a new process in the same environment
    /// for the next build and keeps <c>/tmp</c> (review finding 2: a fresh process, not a fresh environment), so it is
    /// emptied before every build: nothing a build left there reaches the next studio's build.
    /// </summary>
    public static class ScratchSpace
    {
        /// <summary>Deletes everything in <paramref name="directory"/>, never following a link out of it.</summary>
        public static void Wipe(string directory)
        {
            var root = new DirectoryInfo(directory);
            if (!root.Exists) return;
            foreach (var entry in root.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false }))
                Remove(entry);
        }

        static void Remove(FileSystemInfo entry)
        {
            // A link is removed as a link: what it points at may be outside the scratch space.
            // Its attributes are left alone: setting them may follow the link.
            if (entry.LinkTarget != null)
            {
                entry.Delete();
                return;
            }
            if (entry is FileInfo)
            {
                entry.Attributes = FileAttributes.Normal;
                entry.Delete();
                return;
            }
            var directory = (DirectoryInfo)entry;
            foreach (var inner in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false }))
                Remove(inner);
            directory.Attributes = FileAttributes.Normal;
            directory.Delete(false);
        }
    }
}
