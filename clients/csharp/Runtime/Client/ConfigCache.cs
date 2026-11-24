using System;
using System.IO;

namespace Wardx
{
    /// <summary>
    /// The last sync response that carried a Remote Config snapshot, kept on disk so a start
    /// without network resolves the same values and experiments as the previous run.
    /// </summary>
    static class ConfigCache
    {
        public static string Load(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static void Save(string path, string response)
        {
            var temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
                File.WriteAllText(temp, response);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                // The snapshot stays applied in memory; the next one the server sends is saved again.
            }
        }
    }
}
