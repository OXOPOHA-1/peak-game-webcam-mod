using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;

internal static class MakeIcon
{
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    private static void Main(string[] args)
    {
        using(var bitmap=new Bitmap(64,64))using(var g=Graphics.FromImage(bitmap))
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;g.Clear(Color.FromArgb(18,25,34));
            using(var brush=new SolidBrush(Color.FromArgb(45,183,239)))g.FillEllipse(brush,8,7,48,48);
            using(var brush=new SolidBrush(Color.FromArgb(13,29,40)))g.FillEllipse(brush,18,17,28,28);
            using(var pen=new Pen(Color.White,4))g.DrawEllipse(pen,23,22,18,18);
            using(var pen=new Pen(Color.FromArgb(45,183,239),5)){g.DrawLine(pen,32,53,32,58);g.DrawLine(pen,20,58,44,58);}
            IntPtr handle=bitmap.GetHicon();
            try{using(var icon=Icon.FromHandle(handle))using(var output=File.Create(args[0]))icon.Save(output);}finally{DestroyIcon(handle);}
        }
    }
}
