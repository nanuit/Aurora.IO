using System;

namespace Aurora.IO
{
    public class Directory
    {
        /// <summary>
        /// Ensure that the directory part of the given filename with path is existing, created if needed
        /// </summary>
        /// <param name="fileDirectory">full path to file to create the directory for</param>
        /// <returns>true if the directory had to be created</returns>
        public static bool EnsureFileDirectory(string fileDirectory)
        {
            bool retVal = false;
            string directory = PathLinuxed.GetDirectoryName(fileDirectory) ??
                               throw new ArgumentNullException(nameof(fileDirectory), "path does not contain a directory");
            if (!System.IO.Directory.Exists(directory))
            {
                System.IO.Directory.CreateDirectory(directory);
                retVal = true;
            }
            return (retVal);
        }
        /// <summary>
        /// check the existence of the directory <paramref name="directory"/> and creates it if not
        /// </summary>
        /// <param name="directory"></param>
        /// <returns>true if the directory has been created</returns>
        public static bool EnsureDirectory(string directory)
        {
            bool retVal = false;
            if (!System.IO.Directory.Exists(directory))
            {
                System.IO.Directory.CreateDirectory(directory);
                retVal = true;
            }
            return (retVal);
        }
        /// <summary>
        /// Ensure the existence of a sub directory <paramref name="subDirectory" />  in the directory <paramref name="directory"/>.
        /// If the directory already is this sub directory, it is not added again
        /// </summary>
        /// <param name="directory">directory to be checked for subdirectory and created if not exists</param>
        /// <param name="subDirectory"></param>
        /// <returns>the directory combined with the subDirectory or null if an error occured</returns>
        public static string EnsureSubDirectory(string directory, string subDirectory)
        {
            string retVal = string.Empty;
            if (!string.IsNullOrEmpty(directory) && !string.IsNullOrEmpty(subDirectory))
            {
                string trimmed = Normalize(directory);
                // complete names are compared: "mydata" is not the directory "data"
                if (trimmed.EndsWith("/" + Normalize(subDirectory), StringComparison.InvariantCultureIgnoreCase))
                    directory = directory.Substring(0, trimmed.Length);
                else
                    directory = System.IO.Path.Combine(directory, subDirectory);
                EnsureDirectory(directory);
                retVal = directory;
            }                          
            return (retVal);
        }

        /// <summary>slashes and none at the end, the length of the rest stays the same</summary>
        private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
    }
}
