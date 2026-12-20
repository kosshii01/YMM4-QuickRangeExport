using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Settings;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.VideoFileWriter;

[assembly: AssemblyVersion("0.3.0.0")]
[assembly: AssemblyFileVersion("0.3.0.0")]
namespace QuickRangeExport;

public sealed class QuickExportPlugin : ICommandPlugin
{
    public string Name => "区間クイック書き出し";
    public IEnumerable<PluginCommandBase> Commands { get; } = new PluginCommandBase[] {
        new RangeCommand("Add","区間クイック書き出しアイテムを追加",0),
        new RangeCommand("Selected","選択した範囲を書き出し",2),
        new RangeCommand("All","全範囲を一括書き出し",3),
        new RangeCommand("Cancel","書き出しを中止",4)
    };
    public QuickExportPlugin() { Ui.Register(); }
}
public sealed class RangeCommand(string key, string title, int action) : PluginCommand
{
    public override string Name => "区間書き出し: " + title;
    public override ICommandId<NoParameter> Id => new PluginCommandId<NoParameter>("QuickRangeExport." + key);
    public override void Execute() => Ui.Run(action);
}
internal static class Ui
{
    const string Tag = "QuickRangeExport:v1";
    static readonly ConditionalWeakTable<object, object> Menus = new();
    static bool registered, busy;
    static CancellationTokenSource? cancel;
    static string? outputFolder;
    sealed record Range(int Start,int End,string Name);
    sealed record Context(object Window, object Model, Timeline Timeline, Scenes Scenes, AsyncAwaitStatus Status);
    static Type W(string n) => Type.GetType(n + ", PresentationFramework", true)!;
    static object? Get(object? o,string n) => o?.GetType().GetProperty(n,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)?.GetValue(o);
    static void Set(object o,string n,object? v) => o.GetType().GetProperty(n,BindingFlags.Instance|BindingFlags.Public)!.SetValue(o,v);
    static object New(string n) => Activator.CreateInstance(W(n))!;
    static object? Call(object o,string n,params object[] a) => o.GetType().InvokeMember(n,BindingFlags.Public|BindingFlags.Instance|BindingFlags.InvokeMethod,null,o,a);
    static Delegate Handler(Type type,Action<object,object> action) {
        var p = type.GetMethod("Invoke")!.GetParameters();
        var args=p.Select(x=>System.Linq.Expressions.Expression.Parameter(x.ParameterType)).ToArray();
        return System.Linq.Expressions.Expression.Lambda(type,
            System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(action),
                System.Linq.Expressions.Expression.Convert(args[0],typeof(object)),System.Linq.Expressions.Expression.Convert(args[1],typeof(object))),args).Compile();
    }
    static void On(object o,string n,Action<object,object> fn) {
        var e=o.GetType().GetEvent(n)!; e.AddEventHandler(o,Handler(e.EventHandlerType!,fn));
    }
    internal static void Register() {
        if(registered) return;
        try {
            var t=W("System.Windows.Controls.ContextMenu");
            var opened=t.GetField("OpenedEvent")!.GetValue(null)!;
            var handler=Handler(Type.GetType("System.Windows.RoutedEventHandler, PresentationCore",true)!,MenuOpened);
            var mgr=Type.GetType("System.Windows.EventManager, PresentationCore",true)!;
            mgr.GetMethods().Single(m=>m.Name=="RegisterClassHandler"&&m.GetParameters().Length==4).Invoke(null,new object[]{t,opened,handler,true});
            registered=true;
            // The native timeline item view uses VM.IsHidden to select its gray brush.
            // Install loaded handlers so saved markers are styled immediately, too.
            var loaded=W("System.Windows.FrameworkElement").GetField("LoadedEvent",BindingFlags.Public|BindingFlags.Static|BindingFlags.FlattenHierarchy)!.GetValue(null)!;
            var loadedHandler=Handler(Type.GetType("System.Windows.RoutedEventHandler, PresentationCore",true)!,ObserveView);
            var register=mgr.GetMethods().Single(m=>m.Name=="RegisterClassHandler"&&m.GetParameters().Length==4);
            foreach(var viewName in new[]{"TimelineView","TimelineItemView"}) {
                var view=Type.GetType("YukkuriMovieMaker.Views."+viewName+", YukkuriMovieMaker",false);
                if(view!=null)register.Invoke(null,new object[]{view,loaded,loadedHandler,true});
            }
        } catch(Exception ex) { Log(ex); }
    }
    static void Log(Exception e) {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(),"YMM4-QuickRangeExport.log"),DateTime.Now+" "+e+"\n"); } catch {}
    }
    static object? Owner(object? target) {
        if(target==null) return null;
        try { return W("System.Windows.Window").GetMethod("GetWindow",BindingFlags.Static|BindingFlags.Public)!.Invoke(null,new[]{target}); } catch {return null;}
    }
    static bool IsTimeline(object? target) {
        for(int i=0;target!=null&&i<45;i++) {
            var n=target.GetType().FullName??"";
            if(n.StartsWith("YukkuriMovieMaker.")&&(n.Contains("TimelineView")||n.Contains("TimelineItemView")||n.Contains("TimelineScaleView"))) {
                ObserveModel(Get(target,"DataContext"));return true;
            }
            object? next=null;
            try { next=Type.GetType("System.Windows.Media.VisualTreeHelper, PresentationCore",true)!.GetMethod("GetParent")!.Invoke(null,new[]{target}); } catch {}
            target=next??Get(target,"Parent")??Get(target,"TemplatedParent");
        }
        return false;
    }
    static void MenuOpened(object sender,object args) {
        try {
            var target=Get(sender,"PlacementTarget");
            if(!IsTimeline(target)||Get(sender,"ItemsSource")!=null)return;
            var list=(IList)Get(sender,"Items")!;
            if(Menus.TryGetValue(sender,out var existing) && existing is object[] prior) {
                // Native context menus can be rebuilt on each opening.
                if(prior.All(x=>list.Contains(x))) return;
                foreach(var x in prior) if(list.Contains(x)) list.Remove(x);
                Menus.Remove(sender);
            }
            string[] titles={"区間クイック書き出しアイテムを追加","選択範囲をMP4に書き出し","全範囲をMP4に一括書き出し"};
            int[] actions={0,2,3};
            var added=new List<object>();
            if(list.Count>0) {
                var sep=New("System.Windows.Controls.Separator");list.Add(sep);added.Add(sep);
            }
            for(int i=0;i<titles.Length;i++) {
                int action=actions[i];var item=New("System.Windows.Controls.MenuItem");Set(item,"Header",titles[i]);
                On(item,"Click",(_,__)=>Run(action,Owner(Get(sender,"PlacementTarget"))));list.Add(item);added.Add(item);
            }
            var colors=New("System.Windows.Controls.MenuItem");Set(colors,"Header","範囲アイテムの色を変更");
            foreach(var preset in Palette){
                var entry=New("System.Windows.Controls.MenuItem");Set(entry,"Header",preset.Name);
                On(entry,"Click",(_,__)=>ChangeColor(preset.Hex,Owner(Get(sender,"PlacementTarget"))));
                ((IList)Get(colors,"Items")!).Add(entry);
            }
            list.Add(colors);added.Add(colors);
            Menus.Add(sender,added.ToArray());
        } catch(Exception ex) {Log(ex);}
    }
    static void ChangeColor(string hex,object? owner) {
        try{
            var ctx=Find(owner);
            if(busy||ctx.Status.IsBusy)return;
            var items=ctx.Timeline.SelectedItems.Where(Marker).ToArray();
            if(items.Length==0){Msg("範囲アイテムを選択してください。");return;}
            foreach(var item in items)item.Remark=Tag+"|"+hex;
        }catch(Exception ex){Log(ex);Msg(ex.GetBaseException().Message);}
    }
    static Context Find(object? preferred) {
        var app=W("System.Windows.Application").GetProperty("Current")!.GetValue(null);
        var windows=((IEnumerable)Get(app,"Windows")!).Cast<object>().Where(w=>w.GetType().FullName=="YukkuriMovieMaker.Views.MainView").ToArray();
        var win=windows.Contains(preferred)?preferred:windows.FirstOrDefault(w=>Get(w,"IsActive") is true)??(windows.Length==1?windows[0]:null);
        if(win==null)throw new InvalidOperationException("対象の編集ウィンドウを特定できません。");
        var vm=Get(win,"DataContext")!;
        var model=vm.GetType().GetField("model",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(vm)!;
        return new Context(win,model,(Timeline)Get(model,"Timeline")!,(Scenes)Get(model,"Scenes")!,(AsyncAwaitStatus)Get(model,"AsyncAwaitStatus")!);
    }
    static void Msg(string message) {
        try { W("System.Windows.MessageBox").GetMethod("Show",new[]{typeof(string),typeof(string)})!.Invoke(null,new object[]{"区間クイック書き出し\n\n"+message,"Quick Range Export"}); }catch(Exception e){Log(e);}
    }
    static bool Marker(IItem i) => i is TextItem && (i.Remark==Tag || (i.Remark?.StartsWith(Tag+"|",StringComparison.Ordinal)??false));
    // Keep the real TextItem hidden from the renderer. Only the timeline VM color changes.
    static readonly ConditionalWeakTable<object,object> Views = new();
    static readonly ConditionalWeakTable<object,object> ViewModels = new();
    static readonly ConditionalWeakTable<Timeline,BoundaryGuard> Guards = new();
    static readonly (string Name,string Hex)[] Palette = {
        ("緑","#16846D"),("青","#2479CC"),("オレンジ","#C46B20"),
        ("紫","#8555BB"),("赤","#C34654"),("黄","#A58B22")
    };
    static string HexColor(IItem i) {
        string? r=i.Remark;
        if(r!=null && r.StartsWith(Tag+"|",StringComparison.Ordinal)) {
            string v=r[(Tag.Length+1)..];
            if(v.Length==7&&v[0]=='#'&&uint.TryParse(v[1..],System.Globalization.NumberStyles.HexNumber,null,out _))return v;
        }
        return Palette[0].Hex;
    }
    static void SetPrivate(object o,string name,object v) =>
        o.GetType().GetProperty(name,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.GetSetMethod(true)!.Invoke(o,new[]{v});
    static void ObserveView(object view,object args) {
        try {
            if(!Views.TryGetValue(view,out _)) {
                Views.Add(view,new object());
                On(view,"DataContextChanged",(_,__)=>ObserveView(view,view));
            }
            ObserveModel(Get(view,"DataContext"));
        } catch(Exception ex){Log(ex);}
    }
    static void ObserveModel(object? vm) {
        if(vm==null)return;
        var type=vm.GetType();
        if(!ViewModels.TryGetValue(vm,out _)) {
            ViewModels.Add(vm,new object());
            if(type.FullName=="YukkuriMovieMaker.ViewModels.TimelineItemViewModel" && Get(vm,"Item") is IItem item) {
                var timeline=type.GetField("timeline",BindingFlags.NonPublic|BindingFlags.Instance)?.GetValue(vm) as Timeline;
                if(timeline!=null) {
                    var guard=Watch(timeline);
                    foreach(var name in new[]{"ResizeHeadCommand","ResizeFootCommand","MoveCommand"}) {
                        try {
                            var field=type.GetField("<"+name+">k__BackingField",BindingFlags.Instance|BindingFlags.NonPublic);
                            if(field?.GetValue(vm) is System.Windows.Input.ICommand cmd)
                                field.SetValue(vm,new GuardCommand(cmd,guard,name=="MoveCommand"));
                        } catch(Exception ex){Log(ex);}
                    }
                }
                bool styling=false, wasMarker=false;
                void Style() {
                    if(styling)return;
                    styling=true;
                    try {
                        if(Marker(item)&&item.IsHidden) {
                            wasMarker=true;
                            var hex=HexColor(item);
                            var ct=Type.GetType("System.Windows.Media.Color, PresentationCore",true)!;
                            var c=ct.GetMethod("FromRgb",new[]{typeof(byte),typeof(byte),typeof(byte)})!.Invoke(null,new object[]{
                                Convert.ToByte(hex.Substring(1,2),16),Convert.ToByte(hex.Substring(3,2),16),Convert.ToByte(hex.Substring(5,2),16)})!;
                            if(!Equals(Get(vm,"Color"),c))SetPrivate(vm,"Color",c);
                            if(Get(vm,"IsHidden") is true)SetPrivate(vm,"IsHidden",false);
                        } else if(wasMarker) {
                            wasMarker=false;
                            // Restore native visual settings when this stops being a range.
                            type.GetMethod("UpdateIsHidden",BindingFlags.Instance|BindingFlags.NonPublic)?.Invoke(vm,null);
                            type.GetMethod("LoadIItemProperty",BindingFlags.Instance|BindingFlags.NonPublic)?.Invoke(vm,new object[]{"ItemColor"});
                        }
                    } catch(Exception ex){Log(ex);} finally {styling=false;}
                }
                if(vm is System.ComponentModel.INotifyPropertyChanged npc)
                    npc.PropertyChanged+=(_,e)=>{if(e.PropertyName is "Color" or "IsHidden")Style();};
                // Marker metadata can change without the native color value changing.
                var weakStyle=new WeakReference<Action>(Style);
                // Keep delegate alive with the VM, not with a removed/recreated view.
                ViewModels.Remove(vm);ViewModels.Add(vm,(Action)Style);
                System.ComponentModel.PropertyChangedEventHandler? handler=null;
                handler=(sender,e)=>{
                    if(weakStyle.TryGetTarget(out var style)) {
                        if(e.PropertyName is "Remark" or "IsHidden")style();
                    } else if(sender is IItem oldItem)oldItem.PropertyChanged-=handler;
                };
                item.PropertyChanged+=handler;
                Style();
            } else if(type.FullName=="YukkuriMovieMaker.ViewModels.TimelineViewModel") {
                var timeline=type.GetField("timeline",BindingFlags.NonPublic|BindingFlags.Instance)?.GetValue(vm) as Timeline;
                if(timeline!=null)Watch(timeline);
                void Scan() {
                    if(Get(vm,"Items") is IEnumerable list)foreach(var child in list)ObserveModel(child);
                }
                if(vm is System.ComponentModel.INotifyPropertyChanged npc)
                    npc.PropertyChanged+=(_,e)=>{if(e.PropertyName=="Items")Scan();};
                Scan();
            }
        }
    }
    static BoundaryGuard Watch(Timeline t) => Guards.GetValue(t,x=>new BoundaryGuard(x));
    static int SourceEnd(Timeline t) => (int)Math.Min(int.MaxValue,t.Items.Where(i=>!Marker(i))
        .Select(i=>(long)i.Frame+i.Length).DefaultIfEmpty(0).Max());
    sealed class GuardCommand(System.Windows.Input.ICommand inner,BoundaryGuard guard,bool move) : System.Windows.Input.ICommand {
        public event EventHandler? CanExecuteChanged {add=>inner.CanExecuteChanged+=value;remove=>inner.CanExecuteChanged-=value;}
        public bool CanExecute(object? p)=>inner.CanExecute(p);
        public void Execute(object? p) { inner.Execute(p);guard.Clamp(move); }
    }
    sealed class BoundaryGuard {
        readonly Timeline t;
        readonly SynchronizationContext? sync;
        readonly HashSet<IItem> watched=new(ReferenceEqualityComparer.Instance);
        bool pending,clamping,hasMarkers;
        public BoundaryGuard(Timeline timeline) {
            t=timeline;sync=SynchronizationContext.Current;
            t.PropertyChanged+=(_,e)=>{if(e.PropertyName=="Items"){Subscribe();Post();}};
            Subscribe();Post();
        }
        void Subscribe() {
            var current=new HashSet<IItem>(t.Items,ReferenceEqualityComparer.Instance);
            foreach(var item in watched.Where(x=>!current.Contains(x)).ToArray()) {
                item.PropertyChanged-=Changed;watched.Remove(item);
            }
            foreach(var item in current)if(watched.Add(item))item.PropertyChanged+=Changed;
            hasMarkers=t.Items.Any(Marker);
        }
        void Changed(object? sender,System.ComponentModel.PropertyChangedEventArgs e) {
            if(e.PropertyName=="Remark")hasMarkers=t.Items.Any(Marker);
            if(e.PropertyName is "Frame" or "Length" or "Remark" or "Layer")Post();
        }
        void Post() {
            if(clamping||pending||!hasMarkers)return;
            if(sync==null)return; // drag/menu still clamps synchronously.
            pending=true;
            sync.Post(_=>{pending=false;Clamp(false);},null);
        }
        public void Clamp(bool move) {
            if(clamping||!hasMarkers)return;
            clamping=true;
            try {
                int end=SourceEnd(t);
                // Keep saved annotations if all content is deleted; export is blocked.
                if(end<=0)return;
                bool corrected=false;
                foreach(var item in t.Items.Where(Marker).ToArray()) {
                    if(item.Frame>=0 && (long)item.Frame+item.Length<=end)continue;
                    int len=Math.Clamp(item.Length,1,end);
                    int frame=Math.Clamp(item.Frame,0,end-1);
                    if(move||item.Frame>=end)frame=Math.Min(frame,end-len);
                    len=Math.Min(len,end-frame);
                    int layer=item.Layer;
                    bool Fits(int f,int l,int y)=>!t.Items.Any(x=>!ReferenceEquals(x,item)&&x.Layer==y&&x.Frame<(long)f+l&&(long)x.Frame+x.Length>f);
                    if(!Fits(frame,len,layer)) {
                        // Find the last free span in this layer; never overlap real items.
                        bool found=false;
                        for(int pass=0;pass<=1000&&!found;pass++) {
                            int y=pass==0?layer:pass-1;
                            if(pass>0&&y==layer)continue;
                            int right=end;
                            foreach(var x in t.Items.Where(x=>!ReferenceEquals(x,item)&&x.Layer==y&&x.Frame<end).OrderByDescending(x=>x.Frame)) {
                                int left=(int)Math.Min(end,(long)x.Frame+x.Length);
                                if(right>left) {frame=Math.Max(left,right-len);len=right-frame;layer=y;found=true;break;}
                                right=Math.Min(right,Math.Max(0,x.Frame));
                            }
                            if(!found&&right>0){len=Math.Min(len,right);frame=right-len;layer=y;found=true;}
                        }
                        if(!found)continue;
                    }
                    // Shorten first so each intermediate state is bounded where possible.
                    if(item.Length!=len)item.Length=len;
                    if(item.Frame!=frame)item.Frame=frame;
                    if(item.Layer!=layer)item.Layer=layer;
                    corrected=true;
                }
                if(corrected)t.RefreshTimelineLengthAndMaxLayer();
            } catch(Exception ex){Log(ex);}finally{clamping=false;}
        }
    }

    static string Label(IItem i)=>((TextItem)i).Text;
    internal static async void Run(int action,object? owner=null) {
        try {
            if(action==4) {cancel?.Cancel();return;}
            if(busy){Msg("書き出し中です。");return;}
            var ctx=Find(owner);var t=ctx.Timeline;var bounds=Watch(t);
            if(ctx.Status.IsBusy){Msg("YMM4の処理が終了してから操作してください。");return;}
            bounds.Clamp(false);
            if(action==0) {
                int a=t.CurrentFrame;
                int max=t.Items.Where(i=>!Marker(i)).Select(i=>checked(i.Frame+i.Length)).DefaultIfEmpty(0).Max();
                if(a<0||a>=max){Msg("元の動画・素材がある位置に再生ヘッドを移動してください。");return;}
                // Initial bar is ten seconds, limited by the underlying timeline.
                int b=(int)Math.Min((long)max,(long)a+10L*t.VideoInfo.FPS);
                if(b<=a){Msg("範囲を追加できません。");return;}
                var item=new TextItem();item.SetFPS(t.VideoInfo.FPS);item.Text="出力範囲 "+(t.Items.Count(i=>Marker(i))+1).ToString("D3");
                item.Remark=Tag+"|"+Palette[0].Hex;item.IsHidden=true;item.Frame=a;item.Length=b-a;item.Layer=0;
                // First free native layer; prefer below content at this interval.
                int layer=t.Items.Where(Marker).Select(i=>i.Layer).Distinct().OrderBy(l=>l).FirstOrDefault(l=>!t.Items.Any(i=>i.Layer==l&&i.Frame<b&&i.Frame+i.Length>a),-1);
                if(layer<0)layer=Math.Min(999,t.MaxLayer+1);
                if(!t.TryAddItems(new IItem[]{item},a,layer,true))throw new InvalidOperationException("空きレイヤーに追加できません。");
                bounds.Clamp(false);
                return;
            }
            var items=(action==2?t.SelectedItems:t.Items).Where(Marker).OrderBy(i=>i.Frame).ThenBy(i=>i.Layer).ToArray();
            if(items.Length==0){Msg("出力範囲アイテムがありません。");return;}
            if(t.Items.Any(i=>Marker(i)&&!i.IsHidden)){Msg("表示状態になっている範囲アイテムがあります。非表示に戻してから出力してください。");return;}
            int end=t.Items.Where(i=>!Marker(i)).Select(i=>i.Frame+i.Length).DefaultIfEmpty(0).Max();
            var ranges=items.Select(i=>new Range(i.Frame,checked(i.Frame+i.Length),Label(i))).ToArray();
            if(ranges.Any(r=>r.Start<0||r.End<=r.Start||r.End>end)){Msg("素材の長さを超える範囲があります。調整してください。");return;}
            await Export(ctx,ranges);
        }catch(Exception ex){Log(ex);Msg(ex.GetBaseException().Message);}
    }
    static string? SelectFile(Range r) {
        var dlg=New("Microsoft.Win32.SaveFileDialog");
        Set(dlg,"Title","選択範囲のMP4ファイルを保存");
        Set(dlg,"Filter","MP4 動画 (*.mp4)|*.mp4");
        Set(dlg,"DefaultExt",".mp4");
        Set(dlg,"AddExtension",true);
        Set(dlg,"OverwritePrompt",true);
        Set(dlg,"FileName",Safe(r.Name)+".mp4");
        if(outputFolder!=null&&Directory.Exists(outputFolder))Set(dlg,"InitialDirectory",outputFolder);
        if(Call(dlg,"ShowDialog") is not true)return null;
        string filename=(string)Get(dlg,"FileName")!;
        if(!Path.GetExtension(filename).Equals(".mp4",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ファイルの拡張子は.mp4にしてください。");
        outputFolder=Path.GetDirectoryName(filename);
        return filename;
    }
    static string? SelectFolder() {
        var dlg=New("Microsoft.Win32.OpenFolderDialog");Set(dlg,"Title","区間MP4の保存先");
        if(outputFolder!=null&&Directory.Exists(outputFolder))Set(dlg,"InitialDirectory",outputFolder);
        if(Call(dlg,"ShowDialog") is not true)return null;
        return outputFolder=(string)Get(dlg,"FolderName")!;
    }
    static string Safe(string s) { foreach(var c in Path.GetInvalidFileNameChars())s=s.Replace(c,'_');s=s.Trim().TrimEnd('.');return string.IsNullOrWhiteSpace(s)?"範囲":s.Length>70?s[..70]:s; }
    static string Unique(string dir,string stem) {
        string file=Path.Combine(dir,stem+".mp4");for(int i=2;File.Exists(file);i++)file=Path.Combine(dir,stem+"_"+i+".mp4");return file;
    }
    static async Task Export(Context ctx,Range[] ranges) {
        var plugin=PluginLoader.VideoFileWriterPlugins.FirstOrDefault(p=>p.GetType().Name=="FFmpegVideoFileWriterPlugin");
        if(plugin==null)throw new InvalidOperationException("FFmpeg動画出力が見つかりません。");
        if(!plugin.GetFileExtention().TrimStart('.').Equals("mp4",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("YMM4の動画出力でFFmpegの「MP4 / H264 + AAC」などのMP4プリセットを選択してください。");
        if(plugin.NeedDownloadResources())throw new InvalidOperationException("通常の動画出力でFFmpeg出力用リソースを準備してください。");
        string? single=ranges.Length==1?SelectFile(ranges[0]):null;
        if(ranges.Length==1&&single==null)return;
        var dir=single!=null?Path.GetDirectoryName(single):SelectFolder();
        if(string.IsNullOrWhiteSpace(dir))return;
        bool overwrite=single!=null&&File.Exists(single);
        var scene=new Scene(ctx.Timeline,ctx.Scenes,Array.Empty<Guid>());
        var vm=Get(ctx.Window,"DataContext")!;
        var render=vm.GetType().GetMethod("CreateMp4FileAsync",BindingFlags.NonPublic|BindingFlags.Static)??throw new MissingMethodException("YMM4の出力APIが変更されています。");
        var pause=vm.GetType().GetMethod("PausePreviewAsync",BindingFlags.NonPublic|BindingFlags.Instance, null,Type.EmptyTypes,null)??throw new MissingMethodException("プレビュー停止APIが見つかりません。");
        var stop=vm.GetType().GetMethod("StopPreviewPlayerThreadAsync",BindingFlags.NonPublic|BindingFlags.Instance, null,Type.EmptyTypes,null)??throw new MissingMethodException("プレビュースレッド停止APIが見つかりません。");
        var restart=vm.GetType().GetMethod("RestartPreviewPlayerThreadAsync",BindingFlags.NonPublic|BindingFlags.Instance, null,Type.EmptyTypes,null)??throw new MissingMethodException("プレビュー再開APIが見つかりません。");
        var settings=VideoFileWriterSettings.Default;var oldFrom=settings.EncodeFrom;var oldTo=settings.EncodeTo;
        var cts=new CancellationTokenSource();cancel=cts;busy=true;
        object? win=null;int done=0;string? partial=null; IDisposable? guard=null;bool previewStopStarted=false;
        try {
            // Mirror the native OutputMp4File lifecycle: pause, release preview threads,
            // and only then create the writer. Restore preview even on failure/cancel.
            await (Task)pause.Invoke(vm,null)!;
            previewStopStarted=true;
            await (Task)stop.Invoke(vm,null)!;
            guard=ctx.Status.Lock(false);
            win=New("System.Windows.Window");Set(win,"Title","区間クイック書き出し");Set(win,"Width",420d);Set(win,"Height",150d);Set(win,"Owner",ctx.Window);
            var stack=New("System.Windows.Controls.StackPanel");var label=New("System.Windows.Controls.TextBlock");Set(label,"Text","書き出し準備中");
            var bar=New("System.Windows.Controls.ProgressBar");Set(bar,"Height",18d);Set(bar,"Maximum",100d);
            var button=New("System.Windows.Controls.Button");Set(button,"Content","中止");On(button,"Click",(_,__)=>cts.Cancel());
            var children=(IList)Get(stack,"Children")!;children.Add(label);children.Add(bar);children.Add(button);Set(win,"Content",stack);
            On(win,"Closing",(_,e)=>{if(busy){cts.Cancel();Set(e,"Cancel",true);}});
            Call(win,"Show");Set(ctx.Window,"IsEnabled",false);
            var progress=new ProgressMessage();
            var sync=SynchronizationContext.Current;
            int current=0;
            progress.PropertyChanged+=(_,__)=>{
                double rate=progress.Rate;string msg=progress.Message;int n=current;
                sync?.Post(_=>{if(!busy)return;try{Set(label,"Text",$"{n+1}/{ranges.Length}  {msg}");Set(bar,"Value",Math.Clamp(rate*100,0,100));}catch{}},null);
            };
            for(current=0;current<ranges.Length;current++){
                cts.Token.ThrowIfCancellationRequested();
                var r=ranges[current];settings.EncodeFrom=r.Start;settings.EncodeTo=r.End;
                string final=single??Unique(dir,Safe(r.Name));
                partial=Path.Combine(dir,".quickrange-"+Guid.NewGuid().ToString("N")+".mp4");
                Set(label,"Text",$"{current+1}/{ranges.Length}  {r.Name}");Set(bar,"Value",0d);
                await (Task)render.Invoke(null,new object[]{plugin,partial,scene,progress,cts.Token})!;
                cts.Token.ThrowIfCancellationRequested();
                if(!File.Exists(partial)||new FileInfo(partial).Length==0)throw new IOException("MP4が生成されませんでした。");
                File.Move(partial,final,single!=null&&overwrite);partial=null;done++;
            }
        }catch(OperationCanceledException){ }
        finally {
            settings.EncodeFrom=oldFrom;settings.EncodeTo=oldTo;
            if(partial!=null)try{File.Delete(partial);}catch{}
            // Release writer-side busy lock before resuming the preview.
            try { guard?.Dispose(); }
            finally {
                try {
                    if(previewStopStarted) await (Task)restart.Invoke(vm,null)!;
                } finally {
                    busy=false;cancel=null;
                    try{if(win!=null)Call(win,"Close");}catch{}
                    try{Set(ctx.Window,"IsEnabled",true);}catch{}
                    cts.Dispose();
                }
            }
        }
        Msg($"{done}/{ranges.Length} 件のファイルを保存しました。\n{(single!=null&&done==1?single:dir)}");
    }
}
