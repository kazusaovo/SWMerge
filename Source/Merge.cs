using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Diagnostics;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using App=System.Windows.Forms.Application;
using Doc=SolidWorks.Interop.sldworks.IModelDoc2;
using Draw=SolidWorks.Interop.sldworks.IDrawingDoc;
using V=SolidWorks.Interop.sldworks.IView;
using Path=System.IO.Path;
using File=System.IO.File;
using Environment=System.Environment;

[assembly:System.Reflection.AssemblyVersion("2.1.0.0")]
[assembly:System.Reflection.AssemblyFileVersion("2.1.0.0")]
[assembly:System.Reflection.AssemblyProduct("SWMerge 分图同步")]
public class Merge {
    static StringComparer CI=StringComparer.OrdinalIgnoreCase;
    static bool Same(string a,string b){return CI.Equals(a,b);}
    static string Stem(string p){return Path.GetFileNameWithoutExtension(p);}
    static string Dir(string p){return Path.GetDirectoryName(p);}
    static object[] Items(object o){return o as object[]??new object[0];}
    static string[] Sheets(Draw d){return (string[])d.GetSheetNames();}
    static string Current(Draw d){return ((ISheet)d.GetCurrentSheet()).GetName();}
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static string Model(V v){return (v.GetReferencedModelName()??"").Trim();}
    ISldWorks sw;
    Doc start, target;
    string master, folder, logPath;
    int skipped, warnings, repeats;
    List<string> parts=new List<string>();
    HashSet<string> seen=new HashSet<string>(CI), used=new HashSet<string>(CI), scanned=new HashSet<string>(CI);
    Dictionary<string,List<string>> index=new Dictionary<string,List<string>>(CI);

    void Log(string s){
        Console.WriteLine(s);
        if(logPath!=null) File.AppendAllText(logPath,s+Environment.NewLine,new UTF8Encoding(true));
    }
    void Warn(string s){warnings++;Log("【请核对】"+s);}
    void Skip(string s){skipped++;Log("【未合并】"+s);}
    void Add(string path){
        if(String.IsNullOrWhiteSpace(path)||!Path.IsPathRooted(path)){Skip("无有效模型路径 "+path);return;}
        if(seen.Add(path))parts.Add(path);else repeats++;
    }
    void Walk(IComponent2 parent,int depth){
        Check(depth<100,"装配层数异常。");
        foreach(IComponent2 c in Items((object)parent.GetChildren()).Cast<IComponent2>().OrderBy(x=>x.Name2,CI)){
            if(c.IsSuppressed()||c.ExcludeFromBOM)continue;
            if(c.IsVirtual){Skip("虚拟组件 "+c.Name2);continue;}
            string p=c.GetPathName();
            Add(p);
            if(Same(Path.GetExtension(p),".sldasm"))Walk(c,depth+1);
        }
    }
    static IEnumerable<V> Views(Draw d){
        foreach(object g in Items(d.GetViews()))foreach(V v in Items(g))yield return v;
    }
    void Plan(Draw d){
        var views=new List<V>();
        foreach(object group in Items((object)d.GetViews())){
            var vv=Items(group).Cast<V>().ToArray();
            if(vv.Length>0&&!prior.ContainsKey(vv[0].Name))views.AddRange(vv);
        }
        var roots=views.Where(v=>Same(Path.GetExtension(Model(v)),".sldasm")).GroupBy(v=>Model(v),CI).Select(g=>g.First()).ToList();
        Check(roots.Count>0,"请打开并激活装配体的工程图，确保装配视图引用有效。");
        V root=roots.FirstOrDefault(x=>Same(Stem(Model(x)),Stem(master)))??roots[0];
        string asm=Model(root);
        if(roots.Count>1)Warn("包含多个装配体，以此模型为准 "+asm);
        Log("装配模型  "+asm);
        seen.Add(asm);
        foreach(V v in views)foreach(ITableAnnotation t in Items(v.GetTableAnnotations())){
            if(t.Type!=(int)swTableAnnotationType_e.swTableAnnotation_BillOfMaterials)continue;
            IBomTableAnnotation b=t as IBomTableAnnotation;
            if(b==null)continue;
            IBomFeature feature=b.BomFeature;
            if(!Same(feature.GetReferencedModelName(),asm))continue;
            string cfg=feature.TableType==2?root.ReferencedConfiguration:"";
            if(feature.TableType==2){
                object vis=null;string[] cs=feature.GetConfigurations(true,ref vis) as string[];
                if(cs!=null && cs.Length>0&&!cs.Contains(cfg,CI))cfg=cs[0];
                if(cs!=null&&cs.Length>1)Warn("多配置 BOM，采用配置 "+cfg);
            }
            int n=t.RowCount,h=t.GetHeaderCount(),style=t.GetHeaderStyle();
            Log("读取 BOM  "+n+" 行，表头 "+h+" 行，配置 "+(cfg==""?feature.Configuration:cfg));
            for(int i=0;i<n;i++){
                if((style==1&&i<h)||(style==2&&i>=n-h))continue;
                object[] components=Items(b.GetComponents2(i,cfg));
                if(components.Length==0){
                    string row=RowKey(t,i);
                    if(row.Length>0&&previousRows.ContainsKey(row)){
                        foreach(string file in previousRows[row])Add(file);
                        currentRows[row]=previousRows[row];
                        Log("依据上轮同一 BOM 行恢复引用 "+(i+1));continue;
                    }
                    if(row.Length==0)continue;
                    var cells=row.Split('\t');
                    var models=Refs(asm).Where(x=>Same(Path.GetExtension(x),".sldasm")||Same(Path.GetExtension(x),".sldprt")).Distinct(CI).Where(x=>{
                        string id=Stem(x).Split('_')[0];
                        return id.Length>=6&&cells.Any(y=>Same(y,id)||y.StartsWith(id+"_",StringComparison.OrdinalIgnoreCase));
                    }).ToArray();
                    if(models.Length==1){
                        Add(models[0]);currentRows[row]=models;Log("通过 BOM 图号及装配引用唯一匹配 "+models[0]);continue;
                    }
                    Warn("BOM 表格第 "+(i+1)+" 行未解析到模型。");continue;
                }
                string line=RowKey(t,i);
                if(line.Length>0)currentRows[line]=components.Cast<IComponent2>().Select(c=>c.GetPathName()).Distinct(CI).ToArray();
                foreach(IComponent2 c in components)Add(c.GetPathName());
            }
        }
        if(parts.Count==0){
            Log("无可读取的 BOM 组件，按装配层级和实例名称排序。");
            Doc model=root.ReferencedDocument;
            Check(model!=null,"装配体引用未加载，请以完整模式打开。");
            IConfiguration cfg=(IConfiguration)model.GetConfigurationByName(root.ReferencedConfiguration);
            Check(cfg!=null,"未找到视图引用配置。");
            var r=cfg.GetRootComponent3(true);
            Check(r!=null,"无法读取装配树。");
            Walk(r,0);
        }
        Check(parts.Count>0,"没有可用的零部件。");
        Log("去重后 "+parts.Count+" 个模型，省略 "+repeats+" 个重复引用。");
    }
    IEnumerable<string> Folders(string p){
        foreach(string root in new[]{Dir(p),Dir(master)}.Distinct(CI)){
            yield return root;
            foreach(string sub in new[]{"工程图","图纸","Drawing","Drawings","2D"})yield return Path.Combine(root,sub);
        }
    }
    string[] Refs(string f){
        string[] deps=sw.GetDocumentDependencies2(f,false,false,false) as string[]??new string[0];
        return deps.Where((x,i)=>i%2==1).ToArray();
    }
    bool Candidate(string f){
        return !Same(f,master)&&!Stem(f).StartsWith("~")&&Stem(f).IndexOf("_合并_",StringComparison.OrdinalIgnoreCase)<0;
    }
    void Scan(string dir){
        if(!scanned.Add(dir)||!Directory.Exists(dir))return;
        try{
            foreach(string f in Directory.EnumerateFiles(dir,"*.slddrw").Where(Candidate)){
                try{
                    foreach(string p in Refs(f)){
                        if(!index.ContainsKey(p))index[p]=new List<string>();
                        if(!index[p].Contains(f,CI))index[p].Add(f);
                    }
                }catch(Exception ex){Log("无法读取文件引用 "+f+" "+ex.Message);}
            }
        }catch(Exception ex){Warn("无法检索 "+dir+" "+ex.Message);}
    }
    string Find(string p){
        if(previousSources.ContainsKey(p)&&File.Exists(previousSources[p]))return previousSources[p];
        var dirs=Folders(p).Distinct(CI).ToList();
        var exact=dirs.Select(x=>Path.Combine(x,Stem(p)+".SLDDRW")).Where(x=>File.Exists(x)&&Candidate(x)).ToList();
        if(exact.Count==1)return exact[0];
        foreach(string dir in dirs)Scan(dir);
        List<string> hits;
        if(index.TryGetValue(p,out hits)){
            var valid=hits.Where(x=>dirs.Contains(Dir(x),CI)).ToList();
            var good=valid.Where(x=>exact.Contains(x,CI)).ToList();
            if(good.Count==1)return good[0];
            if(valid.Count==1)return valid[0];
            if(valid.Count>1){Skip("多张候选，请人工选择 "+p+" → "+String.Join(" | ",valid));return null;}
        }
        Skip("未找到唯一匹配的工程图 "+p);return null;
    }
    void Activate(Doc doc){
        int e=0;
        Doc a=(Doc)sw.ActivateDoc3(Path.GetFileName(doc.GetPathName()),false,1,ref e);
        Check(a!=null && Same(a.GetPathName(),doc.GetPathName()),"无法激活 "+doc.GetPathName()+"，错误码 "+e);
    }
    Doc Open(string path,bool readOnly,out bool mine){
        mine=false;
        Doc doc=sw.GetOpenDocumentByName(path) as Doc;
        if(doc==null){
            int e=0,w=0;
            doc=sw.OpenDoc6(path,3,readOnly?3:1,"",ref e,ref w);
            Check(doc!=null,"无法打开 "+path+"，错误码 "+e);
            Check(Same(doc.GetPathName(),path),"已打开另一份同名文件 "+path);
            mine=true;
            Check((w & (1|1024|16384|32768|1048576))==0,"引用异常，请核对 "+path+"，警告码 "+w);
            if((w & ~6)!=0)Warn("打开 "+Path.GetFileName(path)+"，警告码 "+w);
        }
        Check(Same(doc.GetPathName(),path),"模型路径冲突 "+path);
        return doc;
    }
    void Close(Doc doc){
        string path=doc.GetPathName();
        sw.CloseDoc(doc.GetTitle());
        Doc remaining=sw.GetOpenDocumentByName(path) as Doc;
        if(remaining!=null && Same(path,remaining.GetPathName())&&remaining.Visible)
            Warn("未能自动关闭，请核对窗口 "+path);
    }
    static string Label(Doc model,string cfg,string file){
        if(model!=null)foreach(string key in new[]{"图号","图样代号","Drawing Number","Drawing No.","DrawingNo","零件号","Part Number","IPN"}){
            foreach(string config in new[]{cfg,""}){
                string val=(model.GetCustomInfoValue(config,key)??"").Trim();
                if(Regex.IsMatch(val,@"^[\p{L}\d][\p{L}\d ._\-]{1,59}$")&&Regex.IsMatch(val,@"\d"))return val;
            }
        }
        string s=Stem(file);
        var match=Regex.Match(s,@"^([A-Za-z0-9.-]*\d[A-Za-z0-9.-]*)[_ ]");
        return match.Success?match.Groups[1].Value:s;
    }
    static string Signature(Draw d){
        var list=new List<string>();
        for(V v=(V)d.GetFirstView();v!=null;v=(V)v.GetNextView()){
            string p=Model(v);
            if(!String.IsNullOrEmpty(p))list.Add(p+"@"+v.ReferencedConfiguration);
        }
        list.Sort(CI);
        return String.Join("|",list);
    }
    static void ShowSheet(Draw d,string name){
        if(!Same(Current(d),name))Check(d.ActivateSheet(name),"无法激活图纸 "+name);
    }
    static Regex property=new Regex("\\$PRP\\s*:\\s*\"([^\"]+)\"",RegexOptions.IgnoreCase);
    Dictionary<int,Dictionary<string,string>> fields=new Dictionary<int,Dictionary<string,string>>();
    static IEnumerable<INote> Notes(Draw d){
        foreach(INote n in Items(((V)d.GetFirstView()).GetNotes()))yield return n;
    }
    static bool IsPageField(string key){
        if(!key.StartsWith("SW-",StringComparison.OrdinalIgnoreCase))return false;
        return !Regex.IsMatch(key,@"^SW-(File Name|Folder Name|文件名称|文件名|文件夹名称|Title|标题|Subject|主题|Author|作者|Comments|备注|Keywords|关键字)",RegexOptions.IgnoreCase);
    }
    Dictionary<string,string> Values(Doc src){
        var vals=new Dictionary<string,string>(CI);
        foreach(INote n in Notes((Draw)src)){
            string raw=n.PropertyLinkedText??"";
            foreach(Match m in property.Matches(raw)){
                string key=m.Groups[1].Value;
                if(IsPageField(key)||vals.ContainsKey(key))continue;
                string val=raw.Trim()==m.Value?n.GetText():src.GetCustomInfoValue("",key);
                vals[key]=val??"";
            }
        }
        return vals;
    }
    void Relink(Draw dst,Dictionary<string,string> vals,int page){
        if(vals.Count==0)return;
        var props=target.Extension.get_CustomPropertyManager("");
        var mapping=new Dictionary<string,string>(CI);
        var check=new Dictionary<string,string>(CI);
        foreach(var pair in vals){
            string key="SWM2_"+page.ToString("000")+"_"+pair.Key;
            Check(props.Add3(key,30,pair.Value,0)==0,"无法新增分图属性 "+key);
            generated.Add(key);
            mapping[pair.Key]=key;
        }
        int changes=0;
        foreach(INote n in Notes(dst)){
            string raw=n.PropertyLinkedText??"";
            if(!property.IsMatch(raw))continue;
            string updated=property.Replace(raw,delegate(Match m){
                string key=m.Groups[1].Value;
                if(!mapping.ContainsKey(key))return m.Value;
                if(raw.Trim()==m.Value)check[mapping[key]]=vals[key];
                return "$PRP:\""+mapping[key]+"\"";
            });
            if(raw!=updated){n.PropertyLinkedText=updated;changes++;}
        }
        Check(changes>0,"未能重建图框属性引用。");
        fields[page]=check;
        Log("  为第 "+page+" 页单独保存 "+changes+" 个注释的文档属性。");
    }
    void VerifyFields(Draw dst,int page){
        Dictionary<string,string> expected;
        if(!fields.TryGetValue(page,out expected))return;
        var missing=new HashSet<string>(expected.Keys,CI);
        foreach(INote n in Notes(dst)){
            string raw=(n.PropertyLinkedText??"").Trim();
            Match m=property.Match(raw);
            if(!m.Success||m.Value!=raw)continue;
            string key=m.Groups[1].Value;
            if(!expected.ContainsKey(key))continue;
            Check((n.GetText()??"").Trim()==expected[key].Trim(),"第 "+page+" 页标题栏值不符 "+key+" 预期 "+expected[key]+" 实际 "+n.GetText());
            missing.Remove(key);
        }
        Check(missing.Count==0,"第 "+page+" 页未找到分图属性 "+String.Join(", ",missing));
    }


    volatile string status="正在读取装配图与材料明细表";
    volatile int percentage;
    volatile bool done;
    Thread panel;
    void Progress(string text,int percent){
        status=text;
        percentage=percent;
    }
    void ShowProgress(){
        panel=new Thread(new ThreadStart(delegate{
            using(var windowIcon=System.Drawing.Icon.ExtractAssociatedIcon(App.ExecutablePath))
            using(var form=new Form()){
                form.Icon=windowIcon;
                form.Text="SOLIDWORKS    |    分图同步";
                form.AutoScaleMode=AutoScaleMode.Dpi;
                form.ClientSize=new System.Drawing.Size(430,125);
                form.FormBorderStyle=FormBorderStyle.FixedDialog;
                form.StartPosition=FormStartPosition.Manual;
                var area=Screen.PrimaryScreen.WorkingArea;
                form.Location=new System.Drawing.Point(area.Right-form.Width-20,area.Bottom-form.Height-20);
                form.ControlBox=false;
                form.TopMost=true;
                form.BackColor=System.Drawing.Color.White;
                var title=new System.Windows.Forms.Label{Left=18,Top=16,Width=394,Height=28,AutoEllipsis=true,UseMnemonic=false,
                    Font=new System.Drawing.Font("Microsoft YaHei UI",10,System.Drawing.FontStyle.Bold)};
                var bar=new ProgressBar{Left=20,Top=53,Width=390,Height=12};
                var tip=new System.Windows.Forms.Label{Left=18,Top=82,Width=394,Height=32,
                    Text="同步期间请暂停操作 SOLIDWORKS，暂勿使用剪贴板。",
                    Font=new System.Drawing.Font("Microsoft YaHei UI",9)};
                form.Controls.AddRange(new Control[]{title,bar,tip});
                using(var tick=new System.Windows.Forms.Timer{Interval=200}){
                    tick.Tick+=delegate{
                        if(done){form.Close();return;}
                        title.Text=status;bar.Value=percentage;
                    };
                    tick.Start();App.Run(form);
                }
            }
        }));
        panel.SetApartmentState(ApartmentState.STA);
        panel.IsBackground=true;panel.Start();
    }


    public static string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SWMerge2");
    static string Enc(string s){return Convert.ToBase64String(Encoding.UTF8.GetBytes(s));}
    static string Dec(string s){return Encoding.UTF8.GetString(Convert.FromBase64String(s));}
    static string Stamp(string s){return File.GetLastWriteTimeUtc(s).Ticks.ToString()+"-"+new FileInfo(s).Length;}
    static string RowKey(ITableAnnotation t,int i){
        var row=Enumerable.Range(0,t.ColumnCount).Select(j=>(t.get_DisplayedText2(i,j,false)??"").Trim()).ToArray();
        return row.All(x=>x.Length==0||x=="-")?"":String.Join("\t",row);
    }
    Dictionary<string,int> prior=new Dictionary<string,int>(CI);
    Dictionary<string,string> previousSources=new Dictionary<string,string>(CI);
    Dictionary<string,string[]> previousRows=new Dictionary<string,string[]>(CI),currentRows=new Dictionary<string,string[]>(CI);
    List<string> oldKeys=new List<string>(),generated=new List<string>();
    string manifest,previousSeed,token;
    const string marker="SWMerge2_LinkID";
    bool silent;
    // Keep the one native section sheet when it has section dimensions using virtual edges.
    HashSet<string> sectionFiles=new HashSet<string>(CI);
    class Page{
        public string title,model,sig,path,source,alias;
        public int id;
        public Dictionary<string,string> values;
    }
    List<Page> planned=new List<Page>();
    Dictionary<string,string> versions=new Dictionary<string,string>(CI);
    static string Finger(Draw g,string page){
        var dims=new List<string>();var tables=new List<string>();
        for(V v=(V)g.GetFirstView();v!=null;v=(V)v.GetNextView()){
            foreach(IAnnotation a in Items(v.GetAnnotations())){
                if(a.GetType()!=4)continue;
                var dd=(IDisplayDimension)a.GetSpecificAnnotation();
                IDimension di=dd.GetDimension2(0);
                Check(di!=null,"无法读取尺寸 "+page+" "+v.Name);
                Check(!a.IsDangling(),"悬空尺寸 "+page+" / "+v.Name+" / "+dd.GetNameForSelection()+" = "+di.Value.ToString("0.####"));
                int count=Items((object)a.GetAttachedEntities3()).Count(o=>o!=null);
                dims.Add(dd.Type2+"@"+Math.Round(di.SystemValue,8).ToString("R",System.Globalization.CultureInfo.InvariantCulture)+"/"+count);
            }
            foreach(ITableAnnotation t in Items(v.GetTableAnnotations())){
                if(t.Type!=2)continue;
                var rows=Enumerable.Range(0,t.RowCount).Select(i=>RowKey(t,i)).Where(s=>s.Length>0);
                tables.Add(String.Join("\n",rows));
            }
        }
        dims.Sort(CI);
        return Signature(g)+"\n"+String.Join("|",dims)+"\n"+String.Join("\n",tables);
    }
    static void VerifyPage(Doc doc,Page p,bool rebuild=true){
        Draw g=(Draw)doc;
        ShowSheet(g,p.title);
        if(rebuild)doc.ForceRebuild3(false);
        string actual=Finger(g,p.title);
        if(!Same(actual,p.sig)){
            var l=p.sig.Split('\n');var r=actual.Split('\n');
            string err=!Same(l[0],r[0])?"模型或配置":!Same(l[1],r[1])?"尺寸值、类型或附着数量":"材料明细表";
            throw new Exception(p.title+" 的"+err+"与源图不一致。"+String.Join("；",l.Except(r).Take(3))+" → "+String.Join("；",r.Except(l).Take(3)));
        }
    }
    void Load(){
        string id=start.GetCustomInfoValue("",marker)??"";
        if(id.Length==0){
            Check(!silent,"缺少同步标识。");
            token=Guid.NewGuid().ToString("N");
            return;
        }
        Check(File.Exists(manifest),"未找到此装配图的本机同步清单，已停止以免重复追加。");
        string[] lines=File.ReadAllLines(manifest);
        Check(lines[0]==id && Same(Dec(lines[1]),master),"同步清单与当前工程图不符。");
        token=id;
        foreach(string line in lines.Skip(2)){
            var t=line.Split('|');
            switch(t[0]){
                case "S":prior.Add(Dec(t[1]),int.Parse(t[2]));break;
                case "P":previousSources[Dec(t[1])]=Dec(t[2]);break;
                case "R":previousRows[Dec(t[1])]=t.Skip(2).Select(Dec).ToArray();break;
                case "K":oldKeys.Add(Dec(t[1]));break;
                case "B":previousSeed=Dec(t[1]);break;
            }
        }
        Draw g=(Draw)start;
        foreach(var pair in prior){
            Check(Sheets(g).Contains(pair.Key,CI)&&g.get_Sheet(pair.Key).GetID()==pair.Value,"同步页已改名或被替换，请先核对 "+pair.Key);
        }
    }
    void ReadPages(string path,string model){
        bool own=false;Doc src=null;string was=null;
        try{
            if(!Same(path,master))versions[path]=Stamp(path);
            bool assembly=Same(path,master);
            src=assembly?start:Open(path,true,out own);
            Activate(src);
            Draw g=(Draw)src;
            was=Current(g);
            Check(!g.IsDetailingMode(),"请先退出出详图模式 "+path);
            if(!own&&!assembly)Check(!src.GetSaveFlag(),"请先保存零件图 "+path);
            string label=null;
            if(!assembly){
                V v=Views(g).FirstOrDefault(x=>Same(Model(x),model));
                Check(v!=null,"视图模型路径不符 "+path);
                label=(src.GetCustomInfoValue("","DRW No.")??"").Trim();
                if(!Regex.IsMatch(label,@"[\p{L}\d]"))label=Label(src,"",path);
                if(label==Stem(path))label=Label(v.ReferencedDocument,v.ReferencedConfiguration,path);
            }
            int i=0;
            foreach(string name in Sheets(g)){
                if(assembly&&prior.ContainsKey(name))continue;
                ShowSheet(g,name);
                if(!assembly)src.ForceRebuild3(false);
                var p=new Page{path=path,model=model,source=name,values=Values(src),sig=Finger(g,name)};
                string basis=assembly?name:Regex.Replace(label,@"[^\p{L}\d _().\-]","-").Trim();
                if(!assembly&&basis.Length>50)basis=basis.Substring(0,50);
                string title=basis;
                int j=1;
                while(planned.Any(x=>Same(x.title,title)))title=basis+"-"+(++j);
                p.title=title;
                for(V v=(V)g.GetFirstView();v!=null;v=(V)v.GetNextView()){
                    if(v.GetSection()!=null && v.GetDisplayDimensionCount()>0){sectionFiles.Add(path);break;}
                }
                planned.Add(p);
                i++;
                Log("源页 "+p.title+" ← "+path+" / "+name+"，尺寸 "+p.sig.Split('\n')[1].Split(new[]{'|'},StringSplitOptions.RemoveEmptyEntries).Length+"，无悬空");
            }
            Check(i>0,"没有可用图纸 "+path);
        }finally{
            if(src!=null){
                if(own)Close(src);
                else if(was!=null)ShowSheet((Draw)src,was);
            }
        }
    }
    class Broken:Exception{
        public string source;
        public Broken(string path,Exception ex):base(ex.Message){source=path;}
    }
    void Copy(Page p,int n){
        Doc src=null;bool own=false;string was=null;
        try{
            string from=p.path;
            if(Same(from,master)){
                from=Path.Combine(folder,"Assembly_"+Guid.NewGuid().ToString("N").Substring(0,10)+".SLDDRW");
                File.Copy(backup,from);
            }
            src=Open(from,true,out own);
            Activate(src); Draw g=(Draw)src,dst=(Draw)target;
            was=Current(g);ShowSheet(g,p.source);src.ForceRebuild3(false);src.ClearSelection2(true);
            Check(src.Extension.SelectByID2(p.source,"SHEET",0,0,0,false,0,null,0),"选取失败 "+p.source);
            Log("正在同步 "+p.title);src.EditCopy();Activate(target);target.ClearSelection2(true);
            int count=dst.GetSheetCount();
            Check(dst.PasteSheet(2,1)&&dst.GetSheetCount()==count+1,"粘贴失败 "+p.source);
            ShowSheet(dst,Sheets(dst).Last());
            if(!Same(Current(dst),p.title))((ISheet)dst.GetCurrentSheet()).SetName(p.title);
            Check(Same(Current(dst),p.title),"重命名失败 "+p.title);
            if(p.model!=null)Relink(dst,p.values,n);
            try{VerifyPage(target,p);}
            catch(Exception ex){throw new Broken(p.path,ex);}
        }finally{
            if(src!=null){
                if(own)Close(src);
                else if(was!=null){Activate(src);src.ClearSelection2(true);ShowSheet((Draw)src,was);}
            }
        }
    }
    static string[] Keys(Doc d){return d.GetCustomInfoNames() as string[]??new string[0];}
    void BaseProperties(bool rebase){
        var props=target.Extension.get_CustomPropertyManager("");
        if(rebase){
            foreach(string k in Keys(target))Check(props.Delete2(k)==0,"清理临时属性失败 "+k);
            var from=start.Extension.get_CustomPropertyManager("");
            foreach(string k in Keys(start)){
                if(oldKeys.Contains(k,CI)||Same(k,marker))continue;
                string raw,shown;from.Get2(k,out raw,out shown);
                Check(props.Add3(k,from.GetType2(k),raw??"",0)==0,"保留总装属性失败 "+k);
            }
            for(int i=0;i<5;i++)target.set_SummaryInfo(i,start.get_SummaryInfo(i));
        }else{
            foreach(string k in oldKeys)if(Keys(target).Contains(k,CI))Check(props.Delete2(k)==0,"清理分图属性失败 "+k);
        }
        Check(props.Add3(marker,30,token,2)==0,"无法写入同步标识。");
    }
    void Validate(Doc d,bool ids){
        var g=(Draw)d;
        Check(Sheets(g).SequenceEqual(planned.Select(p=>p.title),CI),"页数或顺序校验失败。");
        int i=0;
        foreach(Page p in planned){
            i++;
            VerifyPage(d,p,ids);
            if(p.model!=null)VerifyFields(g,i);
            else{
                var vals=Values(d);
                foreach(var x in p.values)Check(vals.ContainsKey(x.Key)&&vals[x.Key]==x.Value,"总装图属性变化 "+x.Key);
            }
            if(ids)p.id=((ISheet)g.GetCurrentSheet()).GetID();
            Log("核验通过 "+p.title+"，已核对尺寸、视图、BOM 和图框字段");
        }
        ShowSheet(g,planned[0].title);
    }
    string Stage(string seed){
        fields.Clear();generated.Clear();
        string tmp=Path.Combine(folder,"SWM_"+Guid.NewGuid().ToString("N").Substring(0,12)+".SLDDRW");
        File.Copy(Same(seed,master)?backup:seed,tmp,false);File.SetAttributes(tmp,FileAttributes.Normal);
        bool own=false;
        bool rebase=!Same(seed,master);
        Log("验证底图 "+seed);
        try{
            target=Open(tmp,false,out own);
            Check(own,"临时文件打开冲突");
            Activate(target);
            Draw dst=(Draw)target;
            int pref=(int)swUserPreferenceToggle_e.swDrawingSheetsMatchCustomPropVals;
            if(target.Extension.GetUserPreferenceToggle(pref,0))Check(target.Extension.SetUserPreferenceToggle(pref,0,false),"无法调整各页属性来源。");
            if(!rebase){
                ShowSheet(dst,planned[0].title);
                foreach(string s in prior.Keys){
                    target.ClearSelection2(true);
                    Check(dst.get_Sheet(s).GetID()==prior[s]&&target.Extension.SelectByID2(s,"SHEET",0,0,0,false,0,null,0)&&target.Extension.DeleteSelection2(2)&&!Sheets(dst).Contains(s,CI),"无法安全刷新旧页 "+s);
                }
            }else{
                int j=0;
                foreach(Page p in planned.Where(x=>Same(x.path,seed))){
                    ShowSheet(dst,p.source);p.alias="SWMNative"+(++j);
                    ((ISheet)dst.GetCurrentSheet()).SetName(p.alias);
                }
            }
            BaseProperties(rebase);
            int n=0;
            foreach(Page p in planned){
                Progress("校验 "+(++n)+" / "+planned.Count+"   "+p.title,25+45*n/planned.Count);
                if(Same(p.path,seed)){
                    if(rebase){
                        ShowSheet(dst,p.alias);
                        ((ISheet)dst.GetCurrentSheet()).SetName(p.title);
                        Relink(dst,p.values,n);
                    }
                    continue;
                }
                Copy(p,n);
            }
            Activate(target);
            var wanted=planned.Select(p=>p.title).ToArray();
            if(!Sheets(dst).SequenceEqual(wanted,CI))Check(dst.ReorderSheets(wanted),"图纸排序失败。");
            ShowSheet(dst,wanted[0]);target.ClearSelection2(true);
            int e=0,w=0;
            Check(target.Save3(1,ref e,ref w)&&e==0,"临时校验保存失败 "+e);
            if(w!=0)Warn("保存警告 "+w);
            Close(target);target=null;
            Progress("正在重新打开并逐页检查尺寸",77);
            target=Open(tmp,true,out own);
            Check(own,"无法重新打开验证");
            Activate(target);Validate(target,true);
            return tmp;
        }finally{
            if(own&&target!=null)Close(target);
            target=null;
            Activate(start);
        }
    }


    static string LinkFile(string path){
        string key;
        using(var h=System.Security.Cryptography.SHA256.Create())key=BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).Replace("-","");
        return Path.Combine(root,key+".link");
    }
    public void Prepare(ISldWorks app,Doc d,bool auto,bool quiet){
        silent=auto;sw=app;start=d;
        Check(start!=null&&start.GetType()==3,"请打开并激活已保存的装配工程图。");
        master=start.GetPathName();
        CheckOriginal(start);
        Check(!((Draw)start).IsDetailingMode(),"请以完整模式打开。");
        Check(Stem(master).IndexOf("_合并_",StringComparison.OrdinalIgnoreCase)<0,"请切换回原始装配工程图。");
        folder=Path.Combine(root,"History",DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        Directory.CreateDirectory(folder);
        logPath=Path.Combine(folder,"检查记录.txt");
        manifest=LinkFile(master);
        Log("装配工程图 "+master);
        Log("本机同步清单 "+manifest);
        if(!quiet)ShowProgress();
        versions[master]=Stamp(master);
        backup=Path.Combine(folder,"原装配图.bak");
        File.Copy(master,backup,false);
        string copy=Path.Combine(folder,"Assembly_"+Guid.NewGuid().ToString("N")+".SLDDRW");
        File.Copy(backup,copy,false);
        bool own=false,restore=false;
        Doc snapshot=null;
        try{
            // Keep the same model references loaded while detaching the saved drawing.
            var refs=References((Draw)d);
            snapshot=Open(copy,true,out own);
            Check(own && snapshot.IsOpenedReadOnly(),"无法创建只读总装副本。");
            Check(refs.SequenceEqual(References((Draw)snapshot),CI),"总装副本的视图引用与原图不符，未写回。");
            Check(Stamp(master)==versions[master],"准备期间总装图已变化，未写回。");
            CheckOriginal(d);
            restore=true;
            Close(d);
            start=snapshot;
            Check(sw.GetOpenDocumentByName(master)==null,"无法关闭总装图，未写回。");
            Log("总装已保存并关闭，后续操作使用只读副本。");
            string seed,file;
            using(var hold=new FileStream(master,FileMode.Open,FileAccess.Read,FileShare.Read)){
                CheckContent(hold);
                Activate(start);
                file=BuildStage(out seed);
                Close(snapshot);
                snapshot=null;start=null;
                Check(sw.GetOpenDocumentByName(copy)==null,"无法关闭总装副本，未写回。");
            }
            Commit(file,seed);
            restore=false;
        }finally{
            try{
                if(own && snapshot!=null)Close(snapshot);
            }finally{
                if(restore && File.Exists(master)){
                    try{
                        bool opened;
                        start=Open(master,false,out opened);
                        Activate(start);
                        Log("已返回总装工程图 "+master);
                    }catch(Exception ex){Log("请重新打开总装工程图 "+master+" "+ex.Message);}
                }
            }
        }
    }
    string backup;
    static IEnumerable<string> References(Draw drawing){
        return Views(drawing).Select(v=>Model(v)+"@"+v.ReferencedConfiguration).OrderBy(x=>x,CI).ToArray();
    }
    void CheckOriginal(Doc doc){
        Check(!String.IsNullOrEmpty(master)&&File.Exists(master)&&Same(doc.GetPathName(),master),"请先保存总装工程图并确认文件路径。");
        Check(!doc.GetSaveFlag(),"总装图仍有未保存的修改，请先保存。");
        Check(!doc.IsOpenedReadOnly()&&!new FileInfo(master).IsReadOnly,"总装图为只读，请确认写入权限。");
    }
    void CheckContent(Stream disk){
        using(var saved=File.OpenRead(backup))
        using(var hash=System.Security.Cryptography.SHA256.Create()){
            Check(disk.Length==saved.Length&&hash.ComputeHash(disk).SequenceEqual(hash.ComputeHash(saved)),"总装图内容已变化，已取消写回。");
        }
    }
    string BuildStage(out string seed){
        Load();Plan((Draw)start);
        ReadPages(master,null);
        int step=0;
        foreach(string p in parts){
            Progress("读取分图 "+(++step)+" / "+parts.Count+"   "+Stem(p),step*25/parts.Count);
            string path=Find(p);
            if(path!=null&&used.Add(path))ReadPages(path,p);
        }
        Check(used.Count>0,"无可用分图。");
        foreach(string old in previousSources.Values)Check(used.Contains(old),"原同步分图不再出现在清单，停止以保留旧页 "+old);
        seed=previousSeed!=null&&used.Contains(previousSeed)?previousSeed:master;
        if(previousSeed==null && sectionFiles.Count==1&&!sectionFiles.Contains(master)){
            seed=sectionFiles.First();
            Log("有一份带尺寸剖面图，保留其原生剖面。");
        }
        string file;
        try{file=Stage(seed);}
        catch(Broken ex){
            Check(Same(seed,master)&&!Same(ex.source,master),"尺寸或表格校验未通过 "+ex.Message);
            Log("直接复制出现异常，保留问题页原生结构并重新验证 "+ex.Message);
            seed=ex.source;
            file=Stage(seed);
        }
        Log("已通过暂存验证 "+file+"，只读副本修改标记 "+start.GetSaveFlag());
        return file;
    }


    void Commit(string file,string seed){
        var lines=new List<string>{token,Enc(master),"B|"+Enc(seed)};
        foreach(Page p in planned.Where(x=>x.model!=null)){
            lines.Add("S|"+Enc(p.title)+"|"+p.id);
            lines.Add("P|"+Enc(p.model)+"|"+Enc(p.path)+"|"+versions[p.path]);
        }
        foreach(var kv in currentRows)lines.Add("R|"+Enc(kv.Key)+"|"+String.Join("|",kv.Value.Select(Enc)));
        foreach(string k in generated)lines.Add("K|"+Enc(k));
        string next=Path.Combine(folder,"next.link");
        File.WriteAllLines(next,lines,Encoding.UTF8);
        foreach(var kv in versions)Check(Stamp(kv.Key)==kv.Value,"运行中源文件已变化，未写回 "+kv.Key);
        Check(sw.GetOpenDocumentByName(master)==null,"同步时总装图被重新打开，已取消写回。");
        Progress("写回并复核原装配工程图",92);
        if(File.Exists(manifest))File.Copy(manifest,Path.Combine(folder,"原清单.bak"));
        string swap=Path.Combine(Dir(master),"~swm"+Guid.NewGuid().ToString("N")+".tmp");
        File.Copy(file,swap,false);
        bool replaced=false;
        try{
            using(var disk=File.OpenRead(master))CheckContent(disk);
            Check(!new FileInfo(master).IsReadOnly,"总装图已变为只读，已取消写回。");
            Check(sw.GetOpenDocumentByName(master)==null,"同步时总装图被重新打开，已取消写回。");
            foreach(var kv in versions)Check(Stamp(kv.Key)==kv.Value,"写回前源文件已变化 "+kv.Key);
            File.Replace(swap,master,null);replaced=true;
            bool mine;
            start=Open(master,false,out mine);
            Check(mine&&Same(start.GetPathName(),master)&&start.GetCustomInfoValue("",marker)==token,"原路径复核失败。");
            Activate(start);
            Validate(start,false);
            Log("回读完成，保存标记 "+start.GetSaveFlag());
            if(File.Exists(manifest))File.Replace(next,manifest,null);else File.Move(next,manifest);
            replaced=false;
        }catch{
            if(replaced){
                if(start!=null&&Same(start.GetPathName(),master))Close(start);
                Check(sw.GetOpenDocumentByName(master)==null,"回退前无法关闭，请使用原装配图.bak 恢复 "+folder);
                File.Copy(backup,swap,false);File.Replace(swap,master,null);
                start=null;
            }
            throw;
        }finally{if(File.Exists(swap))File.Delete(swap);}
        Log("已更新原文件 "+master+"，恢复备份 "+backup);
        Progress("同步完成",100);
    }

    [DllImport("user32.dll",SetLastError=true)]static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll")]static extern bool CloseClipboard();
    [DllImport("user32.dll")]static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr h,out int id);
    public static bool Available(){
        if(!OpenClipboard(IntPtr.Zero))return false;
        return CloseClipboard();
    }

    public static bool Changed(string path){
        string link=LinkFile(path);
        if(!File.Exists(link))return false;
        foreach(string l in File.ReadAllLines(link).Skip(2)){
            var v=l.Split('|');if(v[0]!="P")continue;
            var file=Dec(v[2]);if(!File.Exists(file)||Stamp(file)!=v[3])return true;
        }
        return false;
    }
    static bool RunJob(string pid,bool auto,string expected){
        using(var mutex=new Mutex(false,@"Local\SW_DrawingMerge_SingleInstance")){
            try{if(!mutex.WaitOne(0))return false;}catch(AbandonedMutexException){}
            Merge m=new Merge();
            string msg;
            bool ok=false;
            try{
                ISldWorks s=(ISldWorks)Marshal.GetActiveObject("SldWorks.Application");
                Check(pid==null||s.GetProcessID().ToString()==pid,"请在主 SOLIDWORKS 实例中运行。");
                Doc d=(Doc)s.ActiveDoc;
                if(auto&&(d==null||d.GetSaveFlag()||!Same(expected,d.GetPathName())||!Changed(expected)))return true;
                Check(Available(),"剪贴板暂不可用，请保持 Windows 解锁并关闭占用剪贴板的应用。");
                m.Prepare(s,d,auto,false);
                ok=true;
                msg="已更新原装配工程图，共 "+m.planned.Count+" 页。尺寸与图框校验通过。";
                if(!auto)msg+="\r\n\r\n保存分图后，切回已保存的总装图即可同步。请保持托盘程序运行。";
                if(m.skipped+m.warnings>0)msg+="\r\n未合并 "+m.skipped+" 项，提示 "+m.warnings+" 项，请看检查记录。";
            }catch(Exception ex){
                msg="未完成同步，请检查后重新运行。\r\n"+ex.Message;
                if(ex is COMException)msg+="\r\n请确认 SOLIDWORKS 空闲且无弹窗。";
            }finally{
                m.done=true;if(m.panel!=null)m.panel.Join(1000);
                if(m.folder!=null&&Directory.Exists(m.folder)){
                    foreach(string tmp in Directory.GetFiles(m.folder,"*.SLDDRW")){
                        if(Stem(tmp).StartsWith("SWM_")||Stem(tmp).StartsWith("Assembly_"))try{File.Delete(tmp);}catch{}
                    }
                }
                mutex.ReleaseMutex();
            }
            if(m.logPath!=null){
                try{m.Log(msg);}catch{}
                if(!ok||m.skipped+m.warnings>0)msg+="\r\n"+m.logPath;
            }
            if(!auto||!ok||m.skipped+m.warnings>0)MessageBox.Show(msg,"SOLIDWORKS  |  分图同步",MessageBoxButtons.OK,ok?MessageBoxIcon.Information:MessageBoxIcon.Warning,MessageBoxDefaultButton.Button1,MessageBoxOptions.DefaultDesktopOnly);
            return ok;
        }
    }
    static void Watch(){
        using(var guard=new Mutex(false,@"Local\SWMerge2_Tray")){
            try{if(!guard.WaitOne(0))return;}catch(AbandonedMutexException){}
            using(var trayIcon=System.Drawing.Icon.ExtractAssociatedIcon(App.ExecutablePath))
            using(var tray=new NotifyIcon())
            using(var timer=new System.Windows.Forms.Timer()){
                var menu=new ContextMenuStrip();bool pause=false;
                tray.Icon=trayIcon;
                tray.Text="SWMerge 2.1  |  分图同步";
                tray.ContextMenuStrip=menu;
                var paused=menu.Items.Add("暂停自动同步") as ToolStripMenuItem;
                paused.CheckOnClick=true;
                paused.Click+=delegate{pause=paused.Checked;};
                var boot=menu.Items.Add("登录 Windows 后启动监听") as ToolStripMenuItem;
                const string key=@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";
                const string entry="SWMerge2Watch";
                string command="\""+App.ExecutablePath+"\" --watch";
                boot.Checked=(Microsoft.Win32.Registry.GetValue(key,entry,"") as string)==command;
                boot.Click+=delegate{
                    try{
                        if(!boot.Checked)Microsoft.Win32.Registry.SetValue(key,entry,command);
                        else using(var k=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run",true))k.DeleteValue(entry,false);
                        boot.Checked=!boot.Checked;
                    }catch(Exception ex){MessageBox.Show(ex.Message,"SWMerge");}
                };
                menu.Items.Add("查看检查记录和备份",null,delegate{Process.Start("explorer.exe","\""+Path.Combine(root,"History")+"\"");});
                menu.Items.Add("退出分图同步",null,delegate{App.ExitThread();});
                tray.Visible=true;
                var blocked=new HashSet<string>(CI);
                string pending=null;
                timer.Interval=4000;
                timer.Tick+=delegate{
                    if(pause)return;
                    try{
                        ISldWorks app=(ISldWorks)Marshal.GetActiveObject("SldWorks.Application");
                        int foreground;GetWindowThreadProcessId(GetForegroundWindow(),out foreground);
                        if(app.GetProcessID()!=foreground||app.CommandInProgress||!Available()){pending=null;return;}
                        Doc d=(Doc)app.ActiveDoc;
                        if(d==null||d.GetType()!=3){pending=null;return;}
                        string path=d.GetPathName();
                        if(String.IsNullOrEmpty(path)||!Changed(path)){
                            blocked.Remove(path??"");pending=null;return;
                        }
                        if(blocked.Contains(path)||d.IsOpenedReadOnly())return;
                        if(d.GetSaveFlag()){
                            tray.Text="SWMerge 2.1  |  等待保存装配图";pending=null;return;
                        }
                        if(!Same(pending,path)){
                            pending=path;
                            tray.ShowBalloonTip(3000,"分图已保存","即将刷新当前装配图，运行期间请暂停操作。",ToolTipIcon.Info);return;
                        }
                        timer.Stop();pending=null;
                        if(!RunJob(app.GetProcessID().ToString(),true,path))blocked.Add(path);
                        else tray.ShowBalloonTip(2000,"分图同步","已完成检查。",ToolTipIcon.Info);
                        tray.Text="SWMerge 2.1  |  分图同步";
                    }catch{pending=null;}
                    finally{timer.Start();}
                };
                timer.Start();App.Run();tray.Visible=false;
            }
        }
    }
    [STAThread] static int Main(string[] args){
        App.EnableVisualStyles();
        if(args.Length==1&&args[0]=="--watch"){Watch();return 0;}
        if(!RunJob(args.Length==0?null:args[0],false,null))return 1;
        Process.Start(App.ExecutablePath,"--watch");
        return 0;
    }
}
