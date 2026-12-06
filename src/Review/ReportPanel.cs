using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Runs;
using static AlphaDefectAdvisor.AdvisorMenuStyle;
using static AlphaDefectAdvisor.Ui;

namespace AlphaDefectAdvisor;

internal sealed class ReportPanel
{
    const string Ink="f2eee4", Green="88d6b3", Rust="f59b81", Dim="91a7af",
        Active="2b4653", Hover="345362", Detail="203540", ClearFill="00000000";
    static string Title=>T("AI评价报告","AI run review");
    static string Name(string key)=>key switch {
        "cards"=>T("抓牌","Cards"), "ancient"=>T("先古之民","Ancients"), "map"=>T("路线","Route"),
        "event"=>T("事件","Events"), "rest"=>T("营地","Rest sites"), _=>T("全部","All")
    };
    static string P(double value)=>$"{value*100:0.#}%";
    static string Rate(ReviewRow[] sample)=>sample.Length==0?"—":P((double)sample.Count(r=>r.Match)/sample.Length);

    static TNode Add<TNode>(Node p,TNode n) where TNode:Node {p.AddChild(n);return n;}
    static StyleBoxFlat Box(string fill,string edge,int x=0,int y=0,int border=0)
    {
        var b=new StyleBoxFlat {BgColor=new(fill),BorderColor=new(edge),ContentMarginLeft=x,ContentMarginRight=x,
            ContentMarginTop=y,ContentMarginBottom=y};
        b.SetCornerRadiusAll(4);b.SetBorderWidthAll(border);return b;
    }
    static void Face(Control c,int size,string color)
    {
        c.AddThemeFontOverride("font",GD.Load<Font>(BodyFontPath));
        c.ApplyLocaleFontSubstitution(FontType.Regular,"font");
        CardDigits.ApplyReport(c);
        c.AddThemeFontSizeOverride("font_size",size);
        c.AddThemeColorOverride("font_color",new Color(color));
        c.AddThemeConstantOverride("outline_size",0);
    }
    static Label Text(Node p,string text,int size=24,string color=Ink,int width=0,bool grow=false,bool right=false)
    {
        var l=Add(p,new Label {Text=text,MouseFilter=Control.MouseFilterEnum.Ignore,
            VerticalAlignment=VerticalAlignment.Center,CustomMinimumSize=new Vector2(width,0),
            HorizontalAlignment=right?HorizontalAlignment.Right:HorizontalAlignment.Left});
        if(grow){l.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;l.AutowrapMode=TextServer.AutowrapMode.WordSmart;}
        Face(l,size,color);return l;
    }
    static void StyleButton(Button b,bool selected=false,bool quiet=false)
    {
        string fg=selected?Gold:Ink;
        Face(b,23,fg);
        b.MouseDefaultCursorShape=Control.CursorShape.PointingHand;
        StyleBoxFlat State(string fill) {
            var style=Box(fill,Gold,16,8);
            style.SetCornerRadiusAll(2);
            if(selected)style.BorderWidthLeft=4;
            return style;
        }
        b.AddThemeStyleboxOverride("normal",State(selected?Active:quiet?ClearFill:"273f4c"));
        b.AddThemeStyleboxOverride("hover",State(Hover));
        b.AddThemeStyleboxOverride("pressed",State(Active));
        b.AddThemeStyleboxOverride("disabled",State(ClearFill));
        var focus=Box(ClearFill,Gold,0,0,1);focus.ExpandMarginLeft=2;focus.ExpandMarginRight=2;
        focus.ExpandMarginTop=2;focus.ExpandMarginBottom=2;b.AddThemeStyleboxOverride("focus",focus);
        b.AddThemeColorOverride("font_hover_color",new Color("ffe4a0"));
        b.AddThemeColorOverride("font_pressed_color",new Color(Gold));
        b.AddThemeColorOverride("font_focus_color",new Color(fg));
        b.AddThemeColorOverride("font_disabled_color",new Color(Muted));
    }
    static Button ButtonOf(Node p,string text,Action click,bool selected=false,bool quiet=false)
    {
        var b=Add(p,new Button{Text=text,SizeFlagsVertical=Control.SizeFlags.ShrinkCenter});
        StyleButton(b,selected,quiet);b.Pressed+=click;return b;
    }
    static VBoxContainer Column(Node p,int gap=10,bool grow=true)
    {
        var v=Add(p,new VBoxContainer());
        if(grow)v.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        v.AddThemeConstantOverride("separation",gap);return v;
    }
    static HBoxContainer Line(Node p,int gap=16)
    {
        var h=Add(p,new HBoxContainer());h.AddThemeConstantOverride("separation",gap);return h;
    }
    static void Divider(Node p,bool vertical=false,string color=Rule,int thickness=1)=>
        Add(p,new ColorRect{Color=new Color(color),MouseFilter=Control.MouseFilterEnum.Ignore,
            CustomMinimumSize=vertical?new Vector2(thickness,0):new Vector2(0,thickness)});
    static void Clear(Node p)
    {
        foreach(var n in p.GetChildren()){p.RemoveChild(n);n.QueueFree();}
    }
    static void Remove(Node owner,string name)
    {
        if(owner.GetNodeOrNull<Node>(name) is {} old){owner.RemoveChild(old);old.QueueFree();}
    }
    // Copy only the visuals. Duplicating the clickable node would also bind
    // the game's Continue shortcut and could advance the summary behind the report.
    static void EntryStyle(Button button,Control? liveContinue)
    {
        Node? sample=null;
        try {
            if(liveContinue==null) {
                sample=GD.Load<PackedScene>(MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen.NGameOverScreen.AssetPaths.First()).Instantiate();
                liveContinue=sample.FindChild("ContinueButton",true,false) as Control;
            }
            if(liveContinue==null) return;
            var image=(TextureRect)liveContinue.GetNode<TextureRect>("Image").Duplicate(4);
            if(image.Material!=null)image.Material=(Material)image.Material.Duplicate();
            image.MouseFilter=Control.MouseFilterEnum.Ignore;
            var label=(MegaCrit.Sts2.addons.mega_text.MegaLabel)liveContinue.GetNode<Control>("Label").Duplicate(4);
            label.MouseFilter=Control.MouseFilterEnum.Ignore;
            button.Text="";
            button.AccessibilityName=Title;
            foreach(string state in new[]{"normal","hover","pressed","disabled"})
                button.AddThemeStyleboxOverride(state,new StyleBoxEmpty());
            button.AddChild(image);
            image.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            button.AddChild(label);
            label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            label.OffsetLeft=16;label.OffsetRight=-16;label.OffsetTop=-10;label.OffsetBottom=10;
            label.SetTextAutoSize(Title);
            void Tint(bool hover,bool down=false) {
                if(image.Material is ShaderMaterial shader) {
                    shader.SetShaderParameter("s",hover?1.2f:1f);
                    shader.SetShaderParameter("v",down?0.87f:hover?1.4f:1f);
                }
                button.Scale=Vector2.One*(down?0.98f:hover?1.04f:1f);
            }
            button.MouseEntered+=()=>Tint(true);
            button.MouseExited+=()=>Tint(false);
            button.ButtonDown+=()=>Tint(true,true);
            button.ButtonUp+=()=>Tint(button.IsHovered());
        } finally { sample?.Free(); }
    }

    internal static void Attach(Control owner,RunHistory? history,bool ending,bool solo)
    {
        Remove(owner,"AdvisorReviewLayer");Remove(owner,"AdvisorReviewButton");
        if(!solo)return;
        var b=ButtonOf(owner,Title,()=>{
            try {new ReportPanel().Open(owner,history,ending);}
            catch(Exception ex){Remove(owner,"AdvisorReviewLayer");GD.PushWarning("[Advisor review] "+ex);}
        });
        b.Name="AdvisorReviewButton";
        var next=ending ? owner.FindChild("ContinueButton",true,false) as Control : null;

        try { EntryStyle(b,next); }
        catch(Exception ex) {
            foreach(var child in b.GetChildren()) {b.RemoveChild(child);child.QueueFree();}
            b.Text=Title;StyleButton(b);GD.PushWarning("[Advisor review] Button skin: "+ex.Message);
        }
        b.Size=new Vector2(260,58);
        if(!ending || next==null) {
            // Keep the history entry centered, independent of Share and the side arrows.
            b.AnchorLeft=b.AnchorRight=0.5f;
            b.AnchorTop=b.AnchorBottom=0.80f;
            b.OffsetLeft=-130;b.OffsetRight=130;b.OffsetTop=-29;b.OffsetBottom=29;
            b.PivotOffset=b.Size/2;
            // Long decks must scroll clear of the entry. DisplayRun reuses this
            // container for multiplayer too, so restore its original viewport.
            if(!ending && owner.GetNodeOrNull<NScrollableContainer>("ScreenContents") is {} content) {
                var bottom=content.AnchorBottom;
                var offset=content.OffsetBottom;
                bool clip=content.ClipContents;
                content.AnchorBottom=0.80f;content.OffsetBottom=-49;content.ClipContents=true;
                void Refresh()=>content.UpdatePadding(0,25);
                content.Resized+=Refresh;
                Refresh();
                b.TreeExiting+=()=>{
                    if(!GodotObject.IsInstanceValid(content))return;
                    content.Resized-=Refresh;
                    content.AnchorBottom=bottom;content.OffsetBottom=offset;content.ClipContents=clip;
                    Refresh();
                };
            }
            return;
        }
        // Follow the real Continue during its entrance. Do not copy its hotkey.
        var menu=owner.FindChild("MainMenuButton",true,false) as Control;
        var tree=owner.GetTree();
        void Follow() {
            var anchor=GodotObject.IsInstanceValid(next)&&next.IsVisibleInTree() ? next : menu;
            if(!GodotObject.IsInstanceValid(anchor)||!anchor!.IsVisibleInTree()) {b.Hide();return;}
            var origin=owner.GetGlobalTransform().AffineInverse()*anchor.GlobalPosition;
            if(b.Size!=anchor.Size)b.Size=anchor.Size;
            if(b.PivotOffset!=b.Size/2)b.PivotOffset=b.Size/2;
            var pos=(origin-new Vector2(0,b.Size.Y+16)).Round();
            if(b.Position!=pos)b.Position=pos;
            if(b.Modulate!=anchor.Modulate)b.Modulate=anchor.Modulate;
            if(!b.Visible)b.Show();
        }
        tree.ProcessFrame+=Follow;
        b.TreeExiting+=()=>tree.ProcessFrame-=Follow;
        Follow();
    }

    AdvisorInputLayer layer=null!;
    Button? previous;
    List<ReviewRow> rows=[];
    VBoxContainer tabs=null!,list=null!;
    ScrollContainer scroll=null!;
    Label count=null!;
    Button differences=null!,order=null!;
    AdvisorDropdown? actMenu;
    bool byGap,onlyDifferences;
    string group="all";
    int act;
    readonly HashSet<ReviewRow> expanded=[];

    void Back()
    {
        if(actMenu?.DismissMenu()==true)return;
        Close();
    }
    void Close()
    {
        if(!GodotObject.IsInstanceValid(layer)||layer.IsQueuedForDeletion())return;
        layer.Hide();layer.QueueFree();
        if(GodotObject.IsInstanceValid(previous)&&previous!.IsVisibleInTree())previous.GrabFocus();
    }
    void Open(Control owner,RunHistory? history,bool ending)
    {
        if(owner.GetNodeOrNull<CanvasLayer>("AdvisorReviewLayer") is {} old){
            if(!old.IsQueuedForDeletion())return;
            owner.RemoveChild(old);
        }
        rows=RunReview.Read(history,ending,out string issue)
            .OrderBy(r=>r.Act).ThenBy(r=>r.Floor).ToList();
        previous=owner.GetNodeOrNull<Button>("AdvisorReviewButton");
        layer=Add(owner,new AdvisorInputLayer{Name="AdvisorReviewLayer",Layer=110});
        layer.OnInput=e=>{
            if(e is InputEventKey {Pressed:true,Keycode:Key.Escape} || e.IsActionPressed("ui_cancel")){
                owner.GetViewport().SetInputAsHandled();
                if(!e.IsEcho())Back();
            }
        };
        void Hidden(){if(!owner.IsVisibleInTree())Close();}
        owner.VisibilityChanged+=Hidden;
        layer.TreeExiting+=()=>{if(GodotObject.IsInstanceValid(owner))owner.VisibilityChanged-=Hidden;};
        var shade=Add(layer,new ColorRect{Color=new Color(Backdrop),MouseFilter=Control.MouseFilterEnum.Stop});
        shade.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var frame=Add(shade,new Control());
        var sheet=Add(frame,new PanelContainer{Name="ReviewSheet"});
        sheet.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        sheet.AddThemeStyleboxOverride("panel",new StyleBoxEmpty());
        void Fit(){
            Vector2 size=shade.Size;
            float scale=Math.Clamp(Math.Min((size.X-80)/1340,(size.Y-80)/810),0.25f,1);
            frame.Scale=Vector2.One*scale;
            frame.Size=new Vector2(Math.Min(1540,(size.X-80)/scale),Math.Min(960,(size.Y-80)/scale)).Floor();
            frame.Position=((size-frame.Size*scale)/2).Round();
        }
        shade.Resized+=Fit;Fit();
        var back=GD.Load<PackedScene>("res://scenes/ui/back_button.tscn").Instantiate<NBackButton>();
        back.Name="ReviewBack";
        back.Position+=new Vector2(0,-35-back.OffsetBottom);
        shade.AddChild(back);
        back.Connect(NClickableControl.SignalName.Released,Callable.From<NButton>(_=>Back()));
        back.Enable();
        var body=Column(sheet,20);
        var head=Line(body,24);
        Text(head,Title,36,Gold);
        if(history is {Players.Count:1}){
            var player=history.Players[0];
            string role=MegaCrit.Sts2.Core.Models.ModelDb.GetByIdOrNull<MegaCrit.Sts2.Core.Models.CharacterModel>(player.Character)?.Title.GetFormattedText() ?? player.Character.Entry;
            Text(head,role,24,Muted);
            Text(head,$"A{history.Ascension}",24,Muted);
            Text(head,history.Win?T("通关","Victory"):history.WasAbandoned?T("放弃","Abandoned"):T("战败","Defeat"),24,Muted);
            head.TooltipText=history.Seed;
        }
        Divider(body,false,Rule,2);
        if(issue!="")Text(body,issue,23,Rust,0,true);
        if(rows.Count==0){
            var empty=Add(body,new CenterContainer{SizeFlagsVertical=Control.SizeFlags.ExpandFill});
            Text(empty,T("这局还没有可供复盘的单人记录","No saved decisions for this solo run"),27,Muted);
            return;
        }
        var main=Line(body,28);main.SizeFlagsVertical=Control.SizeFlags.ExpandFill;
        var side=Column(main,12,false);side.CustomMinimumSize=new(302,0);
        var scored=rows.Where(r=>r.Counted).ToArray();
        Text(side,T("整局一致率","Overall agreement"),26);
        Text(side,Rate(scored),54,Green);
        int hits=scored.Count(r=>r.Match);
        Text(side,T($"手动选择{scored.Length}次，一致{hits}次",$"{hits} of {scored.Length} manual picks matched"),23,Muted,0,true);
        Divider(side);
        tabs=Column(side,4);
        Divider(main,true);
        var content=Column(main,12);
        var bar=Line(content,12);
        count=Text(bar,"",26,Ink,0,true);
        var acts=actMenu=new AdvisorDropdown{Name="ReviewAct"};
        int[] numbers=[0,..rows.Select(r=>r.Act).Where(a=>a>0).Distinct().Order()];
        var names=numbers.Select(a=>a==0?T("全部幕","All acts"):T($"第{a}幕",$"Act {a}")).ToArray();
        SetupOption(acts,bar,names,()=>{act=numbers[acts.Selected];Refresh();});
        order=ButtonOf(bar,"",()=>{byGap=!byGap;Refresh();});
        differences=ButtonOf(bar,"",()=>{onlyDifferences=!onlyDifferences;Refresh();});
        order.CustomMinimumSize=differences.CustomMinimumSize=new(Ui.Chinese?132:186,54);
        scroll=Add(content,new ScrollContainer{SizeFlagsVertical=Control.SizeFlags.ExpandFill,
            HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled,FollowFocus=true});
        list=Column(scroll,5);
        Divider(content);
        Text(content,T("概率之和可能不是100%","Probabilities may not sum to 100%"),22,Muted);
        Refresh();Fit();
    }

    void Refresh()
    {
        Clear(tabs);Clear(list);
        var scope=rows.Where(r=>act==0||r.Act==act).ToArray();
        foreach(string key in new[]{"all"}.Concat(RunReview.Groups)){
            var sample=scope.Where(r=>r.Counted&&(key=="all"||r.Group==key)).ToArray();
            bool selected=key==group;
            var tab=ButtonOf(tabs,Name(key),()=>{group=key;Refresh();},selected,true);
            tab.Alignment=HorizontalAlignment.Left;
            tab.CustomMinimumSize=new(0,52);
            string color=selected?Gold:sample.Length==0?Dim:Ink;
            var rate=Text(tab,Rate(sample),23,color,0,false,true);
            rate.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            rate.OffsetRight=-14;
            tab.MouseEntered+=()=>rate.AddThemeColorOverride("font_color",new Color(Gold));
            tab.MouseExited+=()=>rate.AddThemeColorOverride("font_color",new Color(color));
            tab.TooltipText=$"{sample.Count(r=>r.Match)}/{sample.Length}";
        }
        var visible=scope.Where(r=>(group=="all"||r.Group==group)&&(!onlyDifferences||r.Counted&&!r.Match)).ToArray();
        if(byGap)visible=visible.OrderByDescending(r=>r.Counted?r.Options.Max(o=>o.Score)-r.Options[r.Selected].Score:-1).ToArray();
        order.Text=byGap?T("分歧优先","Largest gap"):T("按楼层","By floor");
        StyleButton(order,byGap);
        order.TooltipText=T("切换楼层顺序和概率差顺序","Switch between floor and probability gap");
        count.Text=T($"决策记录（{visible.Length}）",$"Decisions ({visible.Length})");
        differences.Text=onlyDifferences?T("显示全部","Show all"):T("只看分歧","Differences only");
        StyleButton(differences,onlyDifferences);
        if(visible.Length==0)Text(list,T("没有符合条件的记录","No matching decisions"),24,Muted);
        foreach(var row in visible)AddRow(row);
        scroll.ScrollVertical=0;
    }
    static string Clean(string value)=>System.Text.RegularExpressions.Regex.Replace(value.Trim().Replace(" · ",Ui.Chinese?"，":", "),@"\s+"," ");
    static string ChoiceName(ReviewRow r,ReviewOption option)
    {
        string text=Clean(option.Name);
        if(r.Group=="cards" && text.StartsWith("拿") && text.Length>1)return text[1..].TrimStart();
        return text;
    }
    // Let the rendered captions set the column width for this language and font.
    // Empty markers share the selected row's width so every option stays aligned.
    static GridContainer ChoiceGrid(Node parent,int columns,int rowGap)
    {
        var grid=Add(parent,new GridContainer{Columns=columns});
        grid.AddThemeConstantOverride("h_separation",9);
        grid.AddThemeConstantOverride("v_separation",rowGap);
        return grid;
    }
    static void Pick(GridContainer grid,ReviewRow r,ReviewOption option,string caption,string color)
    {
        if(caption.Length!=0)Text(grid,caption,23,Muted,0,false,true);
        Text(grid,ChoiceName(r,option),25,color,0,true);
        if(r.Scored)Text(grid,P(option.Score),24,color,100,false,true);
    }
    void AddRow(ReviewRow r)
    {
        var box=Add(list,new PanelContainer());
        string statusColor=r.Counted?(r.Match?Green:Rust):Muted;
        var band=Box("ffffff06",statusColor,20,16);
        band.SetCornerRadiusAll(0);
        band.BorderWidthLeft=4;
        band.BorderColor=band.BorderColor.Darkened(.28f);
        box.AddThemeStyleboxOverride("panel",band);
        var col=Column(box,14);
        var row=Line(col,18);
        var loc=Column(row,3,false);loc.CustomMinimumSize=new(158,0);
        Text(loc,T($"第{r.Act}幕第{r.Floor}层",$"Act {r.Act}, floor {r.Floor}"),23);
        Text(loc,Name(r.Group),23,Muted);
        var choices=Column(row,6);choices.SizeFlagsVertical=Control.SizeFlags.ShrinkCenter;
        if(!string.IsNullOrWhiteSpace(r.Topic))Text(choices,Clean(r.Topic),23,Muted,0,true);
        var chosen=r.Options[r.Selected];
        bool compare=r.Counted&&!r.Match;
        var picks=ChoiceGrid(choices,compare?3:2,6);
        Pick(picks,r,chosen,compare?T("你的选择","You"):"",Ink);
        if(compare)Pick(picks,r,r.Options.MaxBy(x=>x.Score)!,T("AI首选","AI pick"),Gold);
        string status=r.Auto?T("接管","Auto"):!r.Scored?(r.Options[0].Score<0?T("未评分","Unscored"):T("单选","Forced")):
            r.Match?T("一致","Match"):T("分歧","Differs");
        Text(row,status,23,statusColor,Ui.Chinese?84:115,false,true);
        if(r.Scored){
            var detail=Column(col,10);
            detail.Visible=expanded.Contains(r);
            string ToggleText()=>detail.Visible?T("收起","Less"):T("展开","Details");
            Button toggle=null!;
            toggle=ButtonOf(row,ToggleText(),()=>{
                detail.Visible=!detail.Visible;
                if(detail.Visible)expanded.Add(r);else expanded.Remove(r);
                toggle.Text=ToggleText();
                if(detail.Visible&&detail.GetChildCount()==0)Details(detail,r);
            },false,true);
            toggle.CustomMinimumSize=new(Ui.Chinese?84:108,0);
            if(detail.Visible)Details(detail,r);
        }else Add(row,new Control{CustomMinimumSize=new(Ui.Chinese?84:108,0)});
    }
    static void Details(Node parent,ReviewRow r)
    {
        var box=Add(parent,new PanelContainer());
        box.AddThemeStyleboxOverride("panel",Box(Detail,Rule,20,16));
        var col=Column(box,8);
        var head=Line(col,26);
        Text(head,T("候选概率","Option probabilities"),24);
        head.AddSpacer(false);
        Text(head,r.Model,22,Muted);
        if(r.Win is double w)Text(head,T("当时胜率","Win estimate")+" "+P(w),22,Muted);
        double best=r.Options.Max(o=>o.Score);
        var options=ChoiceGrid(col,4,8);
        foreach(int i in Enumerable.Range(0,r.Options.Length).OrderByDescending(i=>r.Options[i].Score)){
            var opt=r.Options[i];
            Text(options,i==r.Selected?T("已选","Picked"):"",22,Green);
            Text(options,ChoiceName(r,opt),23,Ink,0,true);
            var track=Add(options,new ProgressBar{MinValue=0,MaxValue=1,Step=.00001,Value=opt.Score,ShowPercentage=false,
                CustomMinimumSize=new Vector2(300,9),SizeFlagsVertical=Control.SizeFlags.ShrinkCenter});
            track.AddThemeStyleboxOverride("background",Box("354b55",Rule));
            track.AddThemeStyleboxOverride("fill",Box(i==r.Selected?Green:best-opt.Score<=0.000001?Gold:Dim,Rule));
            Text(options,P(opt.Score),23,Ink,96,false,true);
        }
    }
}
