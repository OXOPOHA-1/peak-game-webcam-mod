using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PeakWebcamSetup;

[assembly: AssemblyTitle("PEAK Webcam Setup")]
[assembly: AssemblyDescription("PEAK Webcam graphical installer")]
[assembly: AssemblyProduct("PEAK Webcam")]
[assembly: AssemblyVersion(ReleaseInfo.Version + ".0")]
[assembly: AssemblyFileVersion(ReleaseInfo.Version + ".0")]
[assembly: AssemblyInformationalVersion(ReleaseInfo.Version + "+" + ReleaseInfo.Build)]
[assembly: ComVisible(false)]
[assembly: InternalsVisibleTo("PeakWebcamSetup.Tests")]
