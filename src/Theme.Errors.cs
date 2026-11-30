using System;
using System.IO;

namespace SshManager
{
    /// <summary>The part of <see cref="Theme"/> the 2.0 core shares (app/RemoteManager.Core).</summary>
    internal static partial class Theme
    {
        public static bool IsFileError(Exception exception)
        {
            return exception is IOException || exception is UnauthorizedAccessException || exception is System.Security.SecurityException;
        }
    }
}
