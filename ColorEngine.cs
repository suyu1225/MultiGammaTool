using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.IO;
using System.Windows.Forms;

namespace MultiGamma;
public sealed class ColorProfile {
    public double[] Gamma {get;set;} = [1,1,1];
    public double[] Brightness {get;set;} = [100,100,100];
    public double[] Contrast {get;set;} = [100,100,100];
    public double[] Gain {get;set;} = [100,100,100];
    public int? Vibrance {get;set;}
    public int? Hue {get;set;}
    public ColorProfile Copy() => new(){ Gamma=(double[])Gamma.Clone(),Brightness=(double[])Brightness.Clone(),Contrast=(double[])Contrast.Clone(),Gain=(double[])Gain.Clone(),Vibrance=Vibrance,Hue=Hue};
    public bool Valid()=>new[]{Gamma,Brightness,Contrast,Gain}.All(x=>x!=null&&x.Length==3&&x.All(double.IsFinite))&&Gamma.All(x=>x>=.6&&x<=1.8)&&Brightness.All(x=>x>=40&&x<=160)&&Contrast.All(x=>x>=70&&x<=130)&&Gain.All(x=>x>=70&&x<=115);
    public ushort[] Ramp(ushort[] baseline) {
        if(!Valid()||baseline.Length!=768) throw new ArgumentException("Invalid LUT");
        var result=new ushort[768];
        for(int c=0;c<3;c++) for(int i=0;i<256;i++){
            double x=i/255.0;
            double y=Math.Pow(x,1/Gamma[c]);
            double exposure=Math.Pow(2,(Brightness[c]-100)/50); y=y*exposure/(1-y+y*exposure); y=(y-.5)*Contrast[c]/100+.5;
            y=Math.Clamp(y*Gain[c]/100,0,1);
            double p=y*255; int lo=(int)p,hi=Math.Min(255,lo+1);
            result[c*256+i]=(ushort)Math.Round(baseline[c*256+lo]*(1-(p-lo))+baseline[c*256+hi]*(p-lo));
        }
        return result;
    }
}
public sealed record MonitorInfo(string Device,string Name,string Id,int X,int Y,int Width,int Height,bool Primary) {
    public override string ToString()=>Name;
}
internal static class Display {
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct DeviceInfo {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string DeviceKey;
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern bool EnumDisplayDevices(string? name,uint index,ref DeviceInfo info,uint flags);
    [DllImport("gdi32.dll",CharSet=CharSet.Unicode)]static extern IntPtr CreateDC(string? driver,string device,string? output,IntPtr init);
    [DllImport("gdi32.dll")]static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]static extern bool GetDeviceGammaRamp(IntPtr dc,[Out] ushort[] ramp);
    [DllImport("gdi32.dll")]static extern bool SetDeviceGammaRamp(IntPtr dc,ushort[] ramp);
    public static List<MonitorInfo> List(){
        var result=new List<MonitorInfo>();
        foreach(var screen in Screen.AllScreens){
            var d=new DeviceInfo{cb=Marshal.SizeOf<DeviceInfo>()};
            bool ok=EnumDisplayDevices(screen.DeviceName,0,ref d,1);
            string name=ok&&!string.IsNullOrWhiteSpace(d.DeviceString)?d.DeviceString:screen.DeviceName;
            string id=ok&&!string.IsNullOrWhiteSpace(d.DeviceID)?d.DeviceID:screen.DeviceName;
            var b=screen.Bounds;
            result.Add(new(screen.DeviceName,name,id,b.X,b.Y,b.Width,b.Height,screen.Primary));
        }
        return result.Select(m=>result.Count(x=>x.Id==m.Id)>1?m with{Id=m.Id+"|"+m.Device}:m).OrderBy(m=>m.X).ThenBy(m=>m.Y).ToList();
    }
    public static ushort[]? Read(string device){
        IntPtr dc=CreateDC("DISPLAY",device,null,IntPtr.Zero); if(dc==IntPtr.Zero)return null;
        try{var r=new ushort[768];return GetDeviceGammaRamp(dc,r)?r:null;}finally{DeleteDC(dc);}
    }
    public static bool Write(string device,ushort[] ramp){
        IntPtr dc=CreateDC("DISPLAY",device,null,IntPtr.Zero);if(dc==IntPtr.Zero)return false;
        try{return SetDeviceGammaRamp(dc,ramp);}finally{DeleteDC(dc);}
    }
    public static bool Matches(ushort[]? a,ushort[] b)=>a!=null&&a.Length==b.Length&&a.Zip(b,(x,y)=>Math.Abs((int)x-y)).Max()<=512;
    public static bool Usable(ushort[]? r)=>r!=null&&r.Length==768&&Enumerable.Range(0,3).All(c=>r[c*256+255]-r[c*256]>20000);
}
internal sealed class NvBackend {
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate IntPtr Query(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int Init();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int Handle([MarshalAs(UnmanagedType.LPStr)]string name,out IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int Dvc(IntPtr h,uint output,ref DvcInfo info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int HueGet(IntPtr h,uint output,ref HueInfo info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int HueSet(IntPtr h,uint output,uint angle);
    [StructLayout(LayoutKind.Sequential)]internal struct DvcInfo{public uint Version;public int Current,Min,Max,Default;}
    [StructLayout(LayoutKind.Sequential)]internal struct HueInfo{public uint Version,Current,Default;}
    Query? query;Handle? handle;Dvc? getDvc,setDvc;HueGet? getHue;HueSet? setHue;
    public bool Available{get;private set;}
    public NvBackend(){
        try{
            var lib=NativeLibrary.Load(Path.Combine(Environment.SystemDirectory,"nvapi64.dll"));
            query=Marshal.GetDelegateForFunctionPointer<Query>(NativeLibrary.GetExport(lib,"nvapi_QueryInterface"));
            if(Load<Init>(0x0150E828)?.Invoke()!=0)return;
            handle=Load<Handle>(0x35C29134);getDvc=Load<Dvc>(0x0E45002D);setDvc=Load<Dvc>(0x4A82C2B1);
            getHue=Load<HueGet>(0x95B64341);setHue=Load<HueSet>(0xF5A0F22C);Available=handle!=null;
        }catch{Available=false;}
    }
    T? Load<T>(uint id)where T:Delegate{var p=query?.Invoke(id)??IntPtr.Zero;return p==IntPtr.Zero?null:Marshal.GetDelegateForFunctionPointer<T>(p);}
    public IntPtr GetHandle(string name)=>Available&&handle!(name,out var h)==0?h:IntPtr.Zero;
    public DvcInfo? ReadDvc(IntPtr h){
        if(h==IntPtr.Zero||getDvc==null||setDvc==null)return null;
        var v=new DvcInfo{Version=0x10000|20};return getDvc(h,0,ref v)==0&&v.Min<v.Max&&v.Current>=v.Min&&v.Current<=v.Max?v:null;
    }
    public HueInfo? ReadHue(IntPtr h){
        if(h==IntPtr.Zero||getHue==null||setHue==null)return null;
        var v=new HueInfo{Version=0x10000|12};return getHue(h,0,ref v)==0&&v.Current<=360&&v.Default<=360?v:null;
    }
    public bool WriteDvc(IntPtr h,int val){
        var v=ReadDvc(h);if(v==null||val<v.Value.Min||val>v.Value.Max)return false;
        var data=new DvcInfo{Version=0x10000|20,Current=val};return setDvc!(h,0,ref data)==0&&ReadDvc(h)?.Current==val;
    }
    public bool WriteHue(IntPtr h,int val)=>val>=0&&val<=359&&ReadHue(h)!=null&&setHue!(h,0,(uint)val)==0&&ReadHue(h)?.Current==val;
}
public sealed record HotkeyBinding(string Key,string Action,string Target,double Value,ColorProfile? Profile=null,string? Name=null);
public sealed class Settings {
    public Dictionary<string,ColorProfile> Profiles{get;set;}=new();
    public List<HotkeyBinding>? Bindings{get;set;}
    public List<HotkeyBinding> EffectiveBindings()=>Bindings??[new(RestoreKey,"RestoreAll","Selected",0),new(NextKey,"Next","Selected",0)];
    public string PreviewKey{get;set;}="Ctrl+Alt+F9";
    public string RestoreKey{get;set;}="Ctrl+Alt+F10";
    public string NextKey{get;set;}="Ctrl+Alt+F11";
    public static string Folder=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MultiGamma");
    public static Settings Read(){try{return JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(Folder,"settings.json")))??new();}catch{return new();}}
    public void Save(){Directory.CreateDirectory(Folder);var p=Path.Combine(Folder,"settings.json");File.WriteAllText(p+".tmp",JsonSerializer.Serialize(this,new JsonSerializerOptions{WriteIndented=true}));File.Move(p+".tmp",p,true);}
}




