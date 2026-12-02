using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace PeakWebcamSetup
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            SetupLog log=null;
            try
            {
                // --lang=ru|en|uk overrides the Windows interface language; anything else means English.
                foreach(string arg in args)if(arg.StartsWith("--lang=",StringComparison.OrdinalIgnoreCase))Lang.Force(arg.Substring(7));
                // Only framework assemblies included with supported Windows are used.
                AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling",false);
                AppContext.SetSwitch("Switch.System.IO.BlockLongPaths",false);
                log=new SetupLog(Path.Combine(Path.GetTempPath(),"PEAK-Webcam-Setup","logs"));
                log.Write("PEAK Webcam Setup "+ReleaseInfo.Version+" build "+ReleaseInfo.Build+" started. CLR="+Environment.Version+" lang="+Lang.Current);
                if(args.Length==2 && args[0]=="--verify-package")
                {
                    string report=Path.GetFullPath(args[1]);string parent=Path.GetDirectoryName(report);
                    Directory.CreateDirectory(parent);
                    string work=Path.Combine(parent,"verify-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(work);
                    try{using(var content=PackageContents.Extract(new EmbeddedPackage(),work,p=>log.Write(p.Message),CancellationToken.None))File.WriteAllText(report,"PASS "+content.Manifest.Version+" "+content.Manifest.Build+Environment.NewLine);}
                    finally{Directory.Delete(work,true);}
                    return 0;
                }
                string game="";for(int i=0;i+1<args.Length;i++)if(args[i]=="--game")game=args[i+1];
                Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                using(var form=new SetupForm(new EmbeddedPackage(),log,game,false))
                {
                    Application.ThreadException+=delegate(object sender,ThreadExceptionEventArgs e){form.UnexpectedError(e.Exception);};
                    Application.Run(form);
                }
                return 0;
            }
            catch(Exception error)
            {
                if(log!=null)log.Write("Startup failed: "+error);
                if(args.Length>0 && args[0]=="--verify-package")return 1;
                MessageBox.Show(Lang.T("Не удалось запустить установщик.\r\n","The installer could not start.\r\n","Не вдалося запустити інсталятор.\r\n")+error.Message+(log==null?"":Lang.T("\r\nЖурнал: ","\r\nLog: ","\r\nЖурнал: ")+log.FilePath),"PEAK Webcam",MessageBoxButtons.OK,MessageBoxIcon.Error);
                return 1;
            }
            finally{if(log!=null)log.Dispose();}
        }
    }
}
