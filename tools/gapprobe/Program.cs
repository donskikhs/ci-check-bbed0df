using System.Diagnostics; using Donskikh.Audio.Analysis;
var dir = Path.Combine(Path.GetTempPath(), "gcprobe-wav"); Directory.CreateDirectory(dir);
var files = Enumerable.Range(0,4).Select(i => Path.Combine(dir, $"t{i}.wav")).ToArray();
for (var i=0;i<4;i++) if(!File.Exists(files[i])) Make(files[i], 118+i*3, 240);
using var me=Process.GetCurrentProcess();
var prio=Enum.Parse<ThreadPriority>(args[3]); if(args[4]=="1")System.Runtime.GCSettings.LatencyMode=System.Runtime.GCLatencyMode.SustainedLowLatency;
var seconds = args.Length>0?int.Parse(args[0]):40; var threads=int.Parse(args[2]);
if(args[1]=="1")Donskikh.Core.MemoryState.ForTest=()=>new(32L<<30,20L<<30,1L<<30);AudioAnalyzer.Analyze(files[0]);
// долгоживущая «медиатека»: 21 000 строк с текстами
var keep=Enumerable.Range(0,21000*12).Select(i=>new string('x',30+i%40)).ToArray();
var hogs=Enumerable.Range(0,int.Parse(args[5])).Select(_=>Process.Start(new ProcessStartInfo("python","tools/gapprobe/hog.py 1 300"){CreateNoWindow=true,UseShellExecute=false})!).ToArray();Thread.Sleep(4000);
GC.Collect(); var stop=false; var done=0; var late=new List<double>();
var p0=GC.GetTotalPauseDuration(); var g=(GC.CollectionCount(0),GC.CollectionCount(1),GC.CollectionCount(2)); var al=GC.GetTotalAllocatedBytes();
var audio=new Thread(()=>{var w=Stopwatch.StartNew();var last=w.Elapsed.TotalMilliseconds;while(!stop){Thread.Sleep(5);var n=w.Elapsed.TotalMilliseconds;if(n-last>40)late.Add(n-last);last=n;}}){Priority=ThreadPriority.Highest};audio.Start();
var maxPause=0.0; var next=-1; var ts=Enumerable.Range(0,threads).Select(_=>new Thread(()=>{while(!stop){AudioAnalyzer.Analyze(files[Interlocked.Increment(ref next)%4]);Interlocked.Increment(ref done);}}){Priority=prio}).ToArray();foreach(var t in ts)t.Start();
var c0=Process.GetCurrentProcess().TotalProcessorTime;var sw=Stopwatch.StartNew(); long idx=0; var nextGc=0.5; while(sw.Elapsed.TotalSeconds<seconds){Thread.Sleep(20);if(sw.Elapsed.TotalSeconds>nextGc){nextGc=sw.Elapsed.TotalSeconds+0.5;GC.Collect(0);}foreach(var k in new[]{GCKind.Ephemeral,GCKind.FullBlocking,GCKind.Background}){var i=GC.GetGCMemoryInfo(k);foreach(var d in i.PauseDurations)maxPause=Math.Max(maxPause,d.TotalMilliseconds);}}
stop=true;foreach(var h in hogs)h.Kill(true);foreach(var t in ts)t.Join();audio.Join();
Console.WriteLine($"[{string.Join(" ",args)}] за {sw.Elapsed.TotalSeconds/done:0.00} с на трек, процессорного {(Process.GetCurrentProcess().TotalProcessorTime-c0).TotalSeconds/done:0.00} с, треков {done}, выделено {(GC.GetTotalAllocatedBytes()-al)/1048576.0/Math.Max(1,done):0} МБ/трек, GC0/1/2 {GC.CollectionCount(0)-g.Item1}/{GC.CollectionCount(1)-g.Item2}/{GC.CollectionCount(2)-g.Item3}, пауз {(GC.GetTotalPauseDuration()-p0).TotalMilliseconds:0} мс, макс {maxPause:0.0} мс, опоздания >40 мс: {late.Count}, >60: {late.Count(x=>x>60)}, >100: {late.Count(x=>x>100)} (до {late.DefaultIfEmpty().Max():0}), память {Process.GetCurrentProcess().WorkingSet64/1048576} МБ, куча {GC.GetTotalMemory(false)/1048576}");
GC.KeepAlive(keep);
static void Make(string path,double bpm,int sec){const int sr=44100;using var f=new BinaryWriter(File.Create(path));int n=sr*sec;f.Write("RIFF"u8);f.Write(36+n*4);f.Write("WAVEfmt "u8);f.Write(16);f.Write((short)1);f.Write((short)2);f.Write(sr);f.Write(sr*4);f.Write((short)4);f.Write((short)16);f.Write("data"u8);f.Write(n*4);var r=new Random(1);var beat=60/bpm*sr;for(int i=0;i<n;i++){var t=(i%beat)/sr;var v=0.6*Math.Exp(-t*18)*Math.Sin(2*Math.PI*55*t)+0.1*Math.Sin(2*Math.PI*220*i/sr)+0.05*(r.NextDouble()-0.5)*Math.Exp(-((i+beat/2)%beat)/sr*40);var s=(short)(v*20000);f.Write(s);f.Write(s);}}
