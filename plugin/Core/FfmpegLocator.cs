using System;
using System.IO;
using PeakWebcam.Media;

namespace PeakWebcam
{
    public static class FfmpegLocator
    {
        public static string Resolve(string configured, string pluginDirectory)
        {
#if LINUX_BRIDGE
            if(!string.IsNullOrEmpty(pluginDirectory))
                return PeakWebcam.Media.LinuxBridgeProcess.Prefix+Path.Combine(pluginDirectory,"linux-bridge.session.json");
#endif
            if (!string.IsNullOrEmpty(configured))
            {
                if (File.Exists(configured)) return configured;
            }

            if (!string.IsNullOrEmpty(pluginDirectory))
            {
                string local = Path.Combine(pluginDirectory, "ffmpeg.exe");
                if (File.Exists(local)) return local;
            }

            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] directories = path.Split(Path.PathSeparator);
            for (int i = 0; i < directories.Length; i++)
            {
                if (string.IsNullOrEmpty(directories[i])) continue;
                try
                {
                    string candidate = Path.Combine(directories[i].Trim(), "ffmpeg.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                }
            }

            return string.Empty;
        }

        public const double RetrySeconds = 5;
        static string cachedConfigured, cachedDirectory, cached;
        static double retryAt;

        // Per-frame callers use this: a found path is returned from cache, and while nothing is found
        // the disk/PATH search runs at most once every RetrySeconds (it used to run every frame). Main thread only.
        public static string ResolveThrottled(string configured, string pluginDirectory)
        {
            double now = MediaClock.Now;
            if (cached != null && configured == cachedConfigured && pluginDirectory == cachedDirectory && (cached.Length > 0 || now < retryAt)) return cached;
            cachedConfigured = configured; cachedDirectory = pluginDirectory; retryAt = now + RetrySeconds;
            return cached = Resolve(configured, pluginDirectory);
        }
    }
}
