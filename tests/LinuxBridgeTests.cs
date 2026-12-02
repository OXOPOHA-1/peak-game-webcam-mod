using System;
using System.IO;
using System.Threading;
using PeakWebcam.Media;

// Cross-process check of the Linux bridge protocol against linux\bridge.py --test-windows
// (see tools\Test-LinuxBridge.ps1). Uses exactly the arguments the plugin sends, so the
// bridge's fixed plans must accept the select decimation and the decoder vflip.
internal static class LinuxBridgeTests
{
    static void Until(Func<bool> condition,int seconds,string reason){double end=MediaClock.Now+seconds;while(MediaClock.Now<end){if(condition())return;Thread.Sleep(10);}throw new Exception(reason);}
    static void Check(bool value,string message){if(!value)throw new Exception(message);}
    public static int Main(string[] args)
    {
        try{
            string executable=LinuxBridgeProcess.Prefix+Path.GetFullPath(args[0]);
            Check(CameraCatalog.Enumerate(executable,CancellationToken.None).Length==0,"Windows test service must not pretend to enumerate Linux devices");
            using var capture=new CaptureService(Console.WriteLine);
            for(int round=0;round<2;round++){
                long stream=round+1;
                capture.Request(new MediaRequest{Executable=executable,Generation=stream,Size=160,Fps=10,Bitrate=180,Mirror=round==1,SyntheticInput="testsrc2=size=320x240:rate=30"});
                using var decoder=new DecoderPipe(executable);int delivered=0;
                Until(()=>{
                    while(capture.TryTake(out var frame)){Check(frame.Stream==stream,"old generation escaped");Check(decoder.Offer(frame),"decoder input failed");}
                    capture.TakePreview()?.Release();
                    if(decoder.TryTake(out var rgba,out int w,out int h,out long decodedStream,out _)){Check(decodedStream==stream,"decoded generation");Check(w==160&&h==160&&rgba.Length==160*160*4,"decoded frame size");delivered++;}
                    return delivered>=25;
                },20,"bridge pipeline did not produce frames: "+capture.Error);
                // 30 fps source, select-decimated to SendFps inside the bridge's capture plan.
                long before=capture.Captured;double start=MediaClock.Now;Thread.Sleep(2000);double rate=(capture.Captured-before)/(MediaClock.Now-start);
                Check(rate>8&&rate<12,"bridge capture decimated to 10 fps: "+rate);
                capture.Request(null);Until(()=>capture.Stopped,8,"camera process did not stop");
                var stale=capture.TakePreview();Check(stale==null,"preview survives stop");
                Console.WriteLine("PASS bridge capture -> x264 -> decode, round "+round+", frames="+delivered+", capture "+rate.ToString("F1")+" fps");
            }
            using(var child=new OwnedProcess(executable,"-re -f lavfi -i testsrc2=size=320x240:rate=30 -vf \"crop=min(iw\\,ih):min(iw\\,ih),scale=160:160:flags=bilinear\" -f rawvideo pipe:1")){
                var frame=new byte[160*160*4];int n=child.Output.Read(frame,0,frame.Length);Check(n>0,"synthetic child data");
                child.SignalStop();Check(child.Reap(),"native child release confirmation");
            }
            Console.WriteLine("PASS authenticated bridge protocol and owned-process lifecycle. Host test is Windows; V4L2/Proton not claimed.");return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}
