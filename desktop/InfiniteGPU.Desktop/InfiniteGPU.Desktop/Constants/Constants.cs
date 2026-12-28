using System;

namespace InfiniteGPU.Desktop.Constants
{
    /// <summary>
    /// Centralized URL constants for the desktop application.
    /// </summary>
    public static class Constants
    {
#if INFINITEGPU_LOCAL_PREVIEW
        internal const string SingleInstanceKey = "InfiniteGPU.Desktop.LocalPreview.Main";
        public const string ProfileDirectory = "InfiniteGPU.Desktop.LocalPreview";
        internal static readonly string PreviewRoot = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProfileDirectory);
#else
        internal const string SingleInstanceKey = "InfiniteGPU.Desktop.Main";
        public const string ProfileDirectory = "InfiniteGPU.Desktop";
#endif

#if DEBUG || INFINITEGPU_LOCAL_PREVIEW
        /// <summary>
        /// Base URI for the backend API in development mode.
        /// </summary>
        public static readonly Uri BackendBaseUri = new("http://localhost:5116/");

        /// <summary>
        /// URI for the frontend application in development mode.
        /// </summary>
        public static readonly Uri FrontendUri = new("http://localhost:5173");
#else
        /// <summary>
        /// Base URI for the backend API in production mode.
        /// </summary>
        public static readonly Uri BackendBaseUri = new("https://api.infinite-gpu.scalerize.fr/");

        /// <summary>
        /// URI for the frontend application in production mode.
        /// </summary>
        public static readonly Uri FrontendUri = new("https://salmon-island-06e155e0f.2.azurestaticapps.net");
#endif
    }
}
