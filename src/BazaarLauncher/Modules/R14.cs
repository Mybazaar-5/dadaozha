using Hud=BazaarLauncher.Modules.CombatAdvisorHudModule;
using DG.Tweening;
using System.Collections.Generic;
using System;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using D=BazaarLauncher.Modules.DesktopR16.Desktop;
namespace BazaarLauncher {
internal static class R14 {
 static TMP_SpriteAsset atlas;
 static float retry;
 static TMP_SpriteAsset Icons(){
  if(!atlas && Time.unscaledTime>=retry){
   retry=Time.unscaledTime+5f;
   foreach(var a in Resources.FindObjectsOfTypeAll<TMP_SpriteAsset>())
    if(a && a.name=="Text_Icon_Atlas_w_Shadows" && a.material && a.spriteSheet){atlas=a;break;}
  }
  return atlas;
 }
 // Exact native sprite names and keyword colours from 17.9 TooltipTypography.
 const string map="最大生命值|生命值上限|最大生命|生命上限|生命值|治疗|回血|回复生命|恢复生命=Health:8FE931;生命再生|再生=Regeneration:8FE930;冷却时间|冷却=Cooldown:00EAC2;加速=Haste:00EAC2;减速=Slow:CCA06E;充能=Charge:00EAC2;冻结|冰冻=Freeze:3EC8F8;灼烧=Burn:FA943E;剧毒|中毒=Poison:0EBE4E;护盾=Shield:F4CF21;伤害=Damage:F3523C;暴击率|暴击=CritChance:F5523C;弹药|重新装填|装填=Ammo:FE8E00;多重释放|多重施放=Multicast:F7C892;飞行=Fly:F5D021;转化|变形=Transform:5AE6E9;摧毁|毁灭=Destroy:C52C41;升级=Upgrade:B3E4E5;吸血=Lifesteal:BD3E7A;金币|收入|价值=Income:F5D021;怒火=Rage:F12261;节奏=Joy:CD5FE5;融合=Fusion:00FDFF;刷新=CoinReroll:F5D021;力量=Strength:F5D021;坚韧=Toughness:8FE931;传说=:FFA852;青铜=:EDA16A;白银=:C0DDED;黄金=:FFCD52;钻石=:45DEFF;经验值|经验=:63CEEC";
 static readonly string[] groups=map.Split(';');
 const string names=@"便携护盾发生器|专家飞行员|冷却剂泄露|弹药储存箱|暴击防护者|炫技飞行员|生体融合臂|直线加速车|金币巧克力|飞行员之翼|飞行员夹克|Z\-护盾|临时灼烧|侧翼暴击|再生药水|冰冻钝器|冷却风扇|冻结射击|冻结秘密|冻结突触|减速目标|初始怒火|前向护盾|剧毒之血|剧毒喷溅|剧毒暴君|剧毒烈焰|剧毒煅炉|剧毒符印|剧毒药水|力量药水|匹配节奏|吸血章鱼|坚韧不拔|备用护盾|应急护盾|应急治疗|应急灼烧|强化护盾|怒火巅峰|怒火爆发|急速冻结|慢性灼烧|持久怒火|按钮护盾|敏捷护盾|暴击之声|暴击支援|暴击时尚|暴击核心|毒性灼烧|治疗大师|治疗药剂|灵感怒火|灼烧梭鱼|灼烧狂怒|灼烧疤痕|灼烧遏制|热能护盾|磁力护盾|穿透怒火|终极怒火|虚空护盾|虹吸护盾|跃动节奏|钻石心脏|钻石獠牙|闪速冻结|静态加速|飞行单车|飞行拖船|飞行药水|麻痹剧毒|黄金点缀|充能站|冷却剂|升级锤|弹药带|节奏棒";
 static readonly Regex tokens=new Regex(@"<[^>]+>|[（(]持有[^）)\n]*[）)]|已满足[（(][^）)\n]*[）)]|「[^」\n]+」|"+names+"|"+Regex.Replace(map,@"=[^;]*","").Replace(';','|'));
 static string Rich(TMP_Text t,string s,bool muted){
  if(string.IsNullOrEmpty(s)||s.Contains("<sprite")||s.Contains("、")||s.Contains(" / ")||s.StartsWith("目标  "))return s;
  var a=Icons();
  if(a)t.spriteAsset=a;
  var sb=new StringBuilder();int pos=0,depth=0;string seen="|";
  foreach(Match m in tokens.Matches(s)){
   string key=m.Value;
   string gap=s.Substring(pos,m.Index-pos);
   if(gap.IndexOf('\n')>=0)seen="|";
   sb.Append(gap);pos=m.Index+m.Length;
   if(key.StartsWith("<color="))depth++;
   if(key=="</color>")depth--;
   if(key.StartsWith("<")||key.StartsWith("已满足")||key.StartsWith("「")||key.StartsWith("（")||key.StartsWith("(")){sb.Append(key);continue;}
   string icon="",color="";
   foreach(string g in groups){
    int split=g.IndexOf('=');
    if(!("|"+g.Substring(0,split)+"|").Contains("|"+key+"|"))continue;
    int sep=g.IndexOf(':');icon=g.Substring(split+1,sep-split-1);color=g.Substring(sep+1);break;
   }
   if(color==""){sb.Append(key);continue;}
   bool draw=icon!="" && a && seen=="|" && a.GetSpriteIndexFromName(icon)>=0;
   if(draw){
    sb.Append("<nobr><voffset=-0.09em><sprite name=\"").Append(icon).Append("\"></voffset>");seen+=icon+"|";
   }
   if(draw && !muted && depth==0)sb.Append("<color=#").Append(color).Append(">").Append(key).Append("</color>");
   else sb.Append(key);
   if(draw)sb.Append("</nobr>");
  }
  return sb.Append(s,pos,s.Length-pos).ToString();
 }
 static Color C(string code){ColorUtility.TryParseHtmlString("#"+code,out var c);return c;}
 static void Style(TMP_Text t,float size,string color){
  var orig=size>=29?D.self.head8:sample; if(!orig)size=size>=29?34:size>=21?24:23;
  if(orig&&orig.font){
   var safeFont=D.ResolveCjkSafeFont8(orig.font);
   if(safeFont!=null){
    t.font=safeFont;
    if(safeFont==orig.font&&orig.fontSharedMaterial)t.fontSharedMaterial=orig.fontSharedMaterial;
   }
   t.fontStyle=orig.fontStyle;t.fontWeight=orig.fontWeight;t.characterSpacing=orig.characterSpacing;
   if(orig.fontSize>0)size=orig.fontSize*(size>=29?.59f:size>=21?.635f:.59f);
  }
  t.fontSize=size;t.color=C(color);t.enableAutoSizing=false;t.lineSpacing=orig?orig.lineSpacing:6;t.alignment=TextAlignmentOptions.TopLeft;
  t.raycastTarget=false;t.textWrappingMode=TextWrappingModes.Normal;t.overflowMode=TextOverflowModes.Overflow;
  var l=t.GetComponent<LayoutElement>();if(l){l.preferredHeight=-1;l.minHeight=-1;}
 }
 static void Text(D d,TMP_Text t,string s,bool muted){
  if(!t)return;
  try{d.Draw12(t,Rich(t,s,muted));}catch{d.Draw12(t,s);}
 }
 public static void Row(D d,Transform row,int state){
  if(!row)return;
  var title=row.Find("Title")?.GetComponent<TMP_Text>();if(!title)return;
  var desc=row.Find("Desc")?.GetComponent<TMP_Text>();
  var frame=row.Find("ChoiceFrame13");if(frame)frame.gameObject.SetActive(false);
  var medal=row.Find("Medal12") as RectTransform;
  bool numbered=medal && medal.gameObject.activeSelf;
  bool muted=state<0;
  var layout=row.GetComponent<VerticalLayoutGroup>();
  if(layout){layout.padding=new RectOffset(numbered?36:2,3,11,9);layout.spacing=4;}
  if(numbered){medal.anchoredPosition=new Vector2(1,-10);var idx=medal.Find("Index").GetComponent<TMP_Text>();idx.fontSize=17;idx.color=C(muted?"BEB5A9":"FFD17A");}
  Style(title,21,muted?"BEB5A9":"FFD17A");
  string name=title.text;
  if(name=="效果" && row.name=="Choice_0" && !numbered)name="";
  title.gameObject.SetActive(name!="");
  if(muted&&!name.Contains("未满足"))name+="<pos=70%>未满足";
  if(state==1&&desc&&desc.text.Contains("已满足")&&name.Length<8)name+="<pos=70%><color=#7DDEAA>已满足</color>";
  if(!numbered && !muted)Text(d,title,name,false);else d.Draw12(title,name);
  if(desc){
   Style(desc,18,muted?"B6ADA3":"FFE7C8");desc.margin=Vector4.zero;
   Text(d,desc,Simple(desc.text,name,desc),muted);
  }
  if(row.name!="Choice_0"&&!row.Find("Rule14")){
   var line=new GameObject("Rule14",typeof(RectTransform),typeof(LayoutElement),typeof(Image));
   var rt=(RectTransform)line.transform;rt.SetParent(row,false);rt.anchorMin=Vector2.up;rt.anchorMax=Vector2.one;
   rt.sizeDelta=new Vector2(-2,1.6f);rt.anchoredPosition=Vector2.zero;
   line.GetComponent<LayoutElement>().ignoreLayout=true;
   var im=line.GetComponent<Image>();im.raycastTarget=false;im.color=C("AB834986");
  }
 }
 public static void Header(D d,RectTransform panel){
  Begin(panel.gameObject);Sample(d);
  var h=panel.Find("HeaderBar");if(!h)return;
  var close=h.Find("BtnCloseEncounterPreview");if(close)close.gameObject.SetActive(false);
  var box=h.GetComponent<HorizontalLayoutGroup>();if(box){box.padding=new RectOffset(0,0,0,0);box.spacing=0;}
  var le=h.GetComponent<LayoutElement>();if(le){le.preferredHeight=-1;le.minHeight=37;}
  var title=h.Find("Title")?.GetComponent<TMP_Text>();if(title)Style(title,30,"FFF0D4");
  var desc=panel.Find("Description")?.GetComponent<TMP_Text>();
  if(desc){if(desc.text=="事件详情")d.Draw12(desc,"");Style(desc,19,"FFE6C4");Text(d,desc,desc.text.Replace("数值按饮品品质列出。","数值随品质变化。"),false);}
  var rules=panel.Find("Rules")?.GetComponent<TMP_Text>();
  if(rules){Style(rules,17,"EED4AD");Text(d,rules,d.Read12(rules),false);}
  var summary=panel.Find("ChoicesHeader")?.GetComponent<TMP_Text>();
  if(summary){if(summary.text=="事件详情"||summary.text=="效果"){summary.text=d.summary12="";var el=summary.GetComponent<LayoutElement>();if(el)el.minHeight=0;}
   Style(summary,17,"F1CA8B");summary.fontSize=20;
   if(summary.text==d.summary12){
    var s=summary.text.Replace(" 项候选\n"," 项候选，").Replace(" 项候选，符合条件 "," 项，符合 ");
    try{d.summary12=Rich(summary,s,false);}catch{d.summary12=s;}summary.text=d.summary12;
   }
  }
  var scroll=panel.Find("EncounterChoicesScroll")?.GetComponent<ScrollRect>();
  if(scroll&&scroll.verticalScrollbar){var rt=(RectTransform)scroll.verticalScrollbar.transform;rt.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,5);}
 }

 static string Simple(string s,string title,TMP_Text label){
  string plain=Regex.Replace(s,@"</?(color|size)[^>]*>",""); 
  if(title.Contains("已满足"))plain=plain.Replace("已满足（","依据（").Replace("已满足(","依据(");
  plain=Regex.Replace(plain,@"基础费用\s*(\d+)金币","<align=right>基础费用  $1 金币</align>");
  plain=Regex.Replace(plain,@"(最左侧没有冷却的[^\n]+?物品)获得","目标  $1\n获得  ");
  var pieces=Regex.Split(plain,@"\s*·\s*(?=(?:白银|黄金|钻石|传说)\s)");
  if(pieces.Length>1&&plain.IndexOf((char)10)<0){
   string prefix=null,last="",first="",end="";bool ok=true;
   foreach(string piece in pieces){
    var m=Regex.Match(piece,@"^(.*?)(青铜|白银|黄金|钻石|传说)\s+([^\d+\-]*)([+\-]?\d+(?:\.\d+)?%?(?:/[+\-]?\d+(?:\.\d+)?%?)*)([^\d]*)$");
    if(!m.Success){ok=false;break;}
    var val=m.Groups[4].Value;
    if(prefix==null){prefix=m.Groups[1].Value+m.Groups[3].Value;first=val;end=m.Groups[5].Value.Trim();}
    else if(m.Groups[1].Length!=0||!prefix.EndsWith(m.Groups[3].Value)||end!=m.Groups[5].Value.Trim()||val.Split('/').Length!=first.Split('/').Length){ok=false;break;}
    last=val;
   }
   if(ok){var a=first.Split('/');var b=last.Split('/');for(int i=0;i<a.Length;i++)if(a[i]!=b[i])a[i]+="～"+b[i].TrimStart('+');plain=prefix.TrimEnd()+"  "+string.Join(" / ",a)+end;}
  }
  
  if(Regex.IsMatch(plain,@"^己方物品永久获得\d+(护盾|治疗|生命再生)$")){
   var rich=Rich(label,plain,false);
   var icon=Regex.Match(rich,@"<nobr>.*?</voffset>");
   if(icon.Success)return icon.Value+"</nobr> "+Regex.Replace(plain,@"^己方物品永久获得(\d+)(.+)$","己方物品 $2 +$1（永久）");
  }
  return plain;
 }

 public static string Empty(object b,string id){return "";}
 public static string Bars(D d,object b,int sec){
  if(b==null)return "等待棋盘数据";
  string top=d.Details12(b,sec);
  string[] keys={"DirectDamage","BurnDamage","PoisonDamage","Shield","EffectiveHeal","EffectiveRegen","EffectiveLifesteal","HealthMaxGain"};
  string[] labels={"直伤","灼烧","剧毒","护盾","有效治疗","生命再生","吸血","生命上限"};
  string[] colors={"FF7658","FFA343","59D885","F4CE59","85EF83","64D6AF","EF91AE","8ADFE8"};
  
  string[] lines=top.Split('\n');
  int cut=lines.Length;
  for(int j=0;j<lines.Length;j++)if(Regex.IsMatch(D.Safe5(lines[j]),"直伤|灼烧|剧毒|护盾|治疗|生命再生|吸血|生命上限")){cut=j;break;}
  var sb=new StringBuilder(string.Join("\n",lines,0,cut));
  for(int i=0;i<keys.Length;i++){
   double v=D.At5(b,keys[i],sec);if(!(v>0))continue;
   double total=D.At5(b,i<3?"TotalDamage":"TotalDefense",sec);
   int len=total>0?Math.Max(1,Math.Min(100,(int)Math.Round(100*v/total))):0;
   sb.Append("\n<color=#").Append(colors[i]).Append(">").Append(labels[i]);
   if(len>0){
    int parts=Math.Max(1,(int)Math.Round(len*.20));
    sb.Append("<pos=34%><size=40%><mspace=0.80em><mark=#").Append(colors[i]).Append("FF>").Append(' ',parts).Append("</mark>");
    if(parts<20)sb.Append("<mark=#AA998244>").Append(' ',20-parts).Append("</mark>");
    sb.Append("</mspace></size>");
   }
   sb.Append("<pos=75%><align=right>").Append(v.ToString("0.#")).Append("</align></color>");
  }
  return sb.ToString();
 }
 static TMP_Text sample;
 static Component source;
 static void Sample(D d){
  var tip=d.eventSource7?d.eventSource7:d.tooltip;
  if(!tip)return;
  if(source==tip&&sample)return;
  source=tip;
  foreach(var t in tip.GetComponentsInChildren<TMP_Text>(true)){
   if(t.name.StartsWith("Passive_EffectText")||t.name.StartsWith("Active_EffectText")){
    if(t.font&&t.fontSize>0){sample=t;break;}
   }
  }
 }
 static GameObject box;
 static CanvasGroup cg;
 static Tween motion;
 static bool hiding;
 static void Begin(GameObject go){
  if(box==go&&cg&&!hiding&&go.activeSelf)return;
  Visible(go,true);
 }
 public static void Visible(GameObject go,bool on){
  if(!go)return;
  var hud=BazaarLauncher.Modules.CombatAdvisorHudModule.Instance;
  if(hud==null||go!=hud._encounterPreviewGo){go.SetActive(on);return;}
  if(on&&go==box&&go.activeSelf&&cg&&!hiding)return;
  if(!on&&(!go.activeSelf||box!=go||!cg||!D.IsEventPreviewEnabled())){if(go==box){if(motion!=null)motion.Kill(false);motion=null;hiding=false;box=null;}go.SetActive(false);return;}
  if(!on&&hiding)return;
  if(motion!=null&&motion.IsActive())motion.Kill(false);motion=null;
  bool fresh=go!=box||!go.activeSelf||!cg;
  box=go;hiding=!on;
  cg=go.GetComponent<CanvasGroup>()??go.AddComponent<CanvasGroup>();
  cg.blocksRaycasts=on;
  if(on){if(fresh)cg.alpha=0;go.SetActive(true);}
  var src=D.self.eventSource7?D.self.eventSource7:D.self.tooltip;
  if(!src)src=source;
  if(src&&src.gameObject.activeInHierarchy){
   try{
    var type=src.GetType().Assembly.GetType("TheBazaar.UI.Tooltips.DesktopTooltipFadeAnimator");
    if(type!=null){
     var animator=Activator.CreateInstance(type,true);
     object[] args=on?new object[]{src,null,null,go.transform.localScale,1f,cg,go.transform,null}:new object[]{src,null,null,go.transform.localScale,cg,go.transform,null};
     motion=type.GetMethod(on?"CreateFadeIn":"CreateFadeOut").Invoke(animator,args) as Tween;
    }
   }catch{motion=null;}
  }
  if(motion==null)motion=DOTweenModuleUI.DOFade(cg,on?1f:0f,on?.05f:.1f).SetUpdate(true).SetDelay(on&&fresh?.1f:0);
 }
 static GameObject report;
 static TMP_Text content;
 static object lastBoard;
 static string lastCard;
 static int lastSec;
 static ScrollRect scroll;
 public static void Watch(D d){
  if(hiding&&box&&cg&&box.activeSelf&&(!motion.IsActive()||cg.alpha<=0)){box.SetActive(false);hiding=false;}
  try{Show(d);
   if(report&&report.activeInHierarchy&&scroll&&content){
    var mouse=UnityEngine.InputSystem.Mouse.current;
    float dy=mouse==null?0:mouse.scroll.ReadValue().y;
    float range=content.rectTransform.rect.height-scroll.viewport.rect.height;
    if(Mathf.Abs(dy)>.001f&&range>1){
     var c=report.GetComponentInParent<Canvas>();
     if(c&&RectTransformUtility.RectangleContainsScreenPoint(scroll.viewport,mouse.position.ReadValue(),c.renderMode==RenderMode.ScreenSpaceOverlay?null:c.worldCamera)){
      scroll.StopMovement();scroll.verticalNormalizedPosition=Mathf.Clamp01(scroll.verticalNormalizedPosition+(Mathf.Abs(dy)>8?dy/120:dy)*92/range);
     }
    }
   }
  }catch(Exception e){if(report)report.SetActive(false);Debug.LogWarning("[R15] "+e.Message);}
 }
 static void Show(D d){
  var slot=d.slot15;var tip=d.tooltip;
  object card=slot&&slot.parent.gameObject.activeInHierarchy&&tip&&D.Get(tip,"IsLocked") is true&&d.state15!=null&&Hud.IsTooltipTriggerChainFeatureEnabled()?Hud.ReadTooltipCurrentCard(tip):null;
  string id=card==null?"":D.Get(card,"InstanceId")+"";
  var board=id!=""?D.Get(D.Get(d.statsModule,"_latestState"),"Board"):null;
  if(board==null||!Hud.IsStrictlyPlayerOwnedBoardCard(card)){if(report&&report.activeSelf)report.SetActive(false);lastCard=null;return;}
  int sec=Hud.GetConfiguredWindowSeconds();
  if(report&&report.transform.parent==slot.parent&&board==lastBoard&&id==lastCard&&lastSec==sec)return;
  string s=Report(board,id,sec);
  if(s==""){if(report)report.SetActive(false);lastCard=null;return;}
  if(!report||report.transform.parent!=slot.parent){
   if(report){report.SetActive(false);UnityEngine.Object.Destroy(report);}
   report=new GameObject("Performance15",typeof(RectTransform),typeof(LayoutElement));
   var rt=(RectTransform)report.transform;rt.SetParent(slot.parent,false);rt.SetSiblingIndex(slot.GetSiblingIndex());
   var view=new GameObject("StatsInset",typeof(RectTransform),typeof(Image),typeof(RectMask2D),typeof(ScrollRect));
   var vr=(RectTransform)view.transform;vr.SetParent(rt,false);vr.anchorMin=Vector2.zero;vr.anchorMax=Vector2.one;
   vr.offsetMin=new Vector2(56,16);vr.offsetMax=new Vector2(-56,-16);
   view.GetComponent<Image>().color=C("24130739");
   var divider=new GameObject("StatsRule",typeof(RectTransform),typeof(Image));
   var line=(RectTransform)divider.transform;line.SetParent(rt,false);line.anchorMin=Vector2.up;line.anchorMax=Vector2.one;
   line.sizeDelta=new Vector2(-110,4);line.anchoredPosition=new Vector2(0,-5);
   var im=divider.GetComponent<Image>();im.raycastTarget=false;
   if(d.rule8&&d.rule8.sprite){im.sprite=d.rule8.sprite;im.type=d.rule8.type;}else im.color=C("AE864B77");
   scroll=view.GetComponent<ScrollRect>();scroll.horizontal=false;scroll.viewport=vr;scroll.movementType=ScrollRect.MovementType.Clamped;scroll.scrollSensitivity=0;
   content=d.Text14(vr,"",32);content.alignment=TextAlignmentOptions.TopLeft;content.lineSpacing=6;content.color=C("FFE4C1");
   var cr=content.rectTransform;cr.anchorMin=Vector2.up;cr.anchorMax=Vector2.one;cr.pivot=Vector2.up;cr.anchoredPosition=new Vector2(6,-3);scroll.content=cr;
  }
  report.SetActive(true);content.spriteAsset=Icons();content.text=s;
  float width=((RectTransform)slot.parent).rect.width;
  if(slot.rect.width>300)width=Math.Min(width,slot.rect.width);
  float height=content.GetPreferredValues(s,Math.Max(300,width-124),10000).y+12;
  content.rectTransform.sizeDelta=new Vector2(-12,height);
  var le=report.GetComponent<LayoutElement>();le.minHeight=le.preferredHeight=Math.Min(308,height+32);le.flexibleWidth=1;
  ((RectTransform)report.transform).SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical,le.preferredHeight);
  if(id!=lastCard||sec!=lastSec){scroll.StopMovement();content.rectTransform.anchoredPosition=new Vector2(6,-3);}
  LayoutRebuilder.MarkLayoutForRebuild((RectTransform)slot.parent);
  lastBoard=board;lastCard=id;lastSec=sec;
 }
 public static string Report(object board,string id,int sec){
  object card=null;foreach(object v in D.List5(board,"Cards"))if(id!=""&&id==D.Get(v,"InstanceId")+""){card=v;break;}
  if(card==null)return "";
  var sb=new StringBuilder("<color=#FFD084>战斗表现   <pos=52%>当前阵容  "+sec+" 秒</color>");
  double duration=D.N(board,"DurationMs")/1000.0;
  foreach(string key in new[]{"Damage","Defense"}){
   double v=D.N(card,sec==60?key:key+sec,double.NaN),total=D.At5(board,"Total"+key,sec);
   if(!double.IsNaN(v))sb.Append("\n").Append(key=="Damage"?"本卡直伤":"本卡防御").Append("<pos=52%>").Append(v.ToString("0")).Append("<pos=74%>").Append(total>0?(100*v/total).ToString("0.#")+"%":"—");
  }
  if(duration<=0)return sb.ToString();
  if(duration!=sec)sb.Append("\n<color=#FFD084>触发与联动<pos=52%>统计 "+duration.ToString("0.###")+" 秒</color>");
  double hits=D.N(card,"CastCount"),first=D.N(card,"FirstCastMs",-1);
  if(hits>0){
   sb.Append("\n首次 ").Append(first<0?"未知":(first/1000).ToString("0.##")+" 秒").Append("<pos=55%>触发 "+hits+" 次");
   if(hits>1)sb.Append("\n平均间隔（时长÷次数）<pos=74%>"+(duration/hits).ToString("0.##")+" 秒");
  }else sb.Append("\n未触发");
  foreach(bool incoming in new[]{true,false}){
   var sums=new Dictionary<string,double[]>();var titles=new Dictionary<string,string>();
   foreach(object e in D.List5(board,"SynergyEdges")){
    string src=D.Get(e,"SourceId")+"",dst=D.Get(e,"TargetId")+"",fx=D.Get(e,"EffectType")+"";
    if(incoming?dst!=id||src==id:src!=id)continue;
    string word=fx=="Haste"?"加速":fx=="Charge"?"充能":fx=="Freeze"?"冻结":fx=="Slow"?"减速":"";
    string name=src==dst?"自身":D.Safe5(D.Get(e,incoming?"SourceName":"TargetName"));
    if(word==""||name=="")continue;
    string k=src+"|"+dst+"|"+fx;if(src==""||dst=="")k+="|"+name;
    if(!sums.ContainsKey(k)){sums[k]=new double[2];var a=Icons();titles[k]=(a&&a.GetSpriteIndexFromName(fx)>=0?"<sprite name=\""+fx+"\">":"")+word+"  "+name;}
    sums[k][0]+=D.N(e,"DurationMs");sums[k][1]+=D.N(e,"Count");
   }
   bool header=false;
   foreach(var pair in sums){
    var v=pair.Value;if(v[0]<=0&&v[1]<=0)continue;
    if(!header)sb.Append(incoming?"\n<color=#8CE4D0>受到</color>":"\n<color=#8CE4D0>提供</color>");header=true;
    sb.Append("\n"+titles[pair.Key]+(titles[pair.Key].Length>34?"\n":"")+"<pos=73%>"+(v[0]>0?(v[0]/1000).ToString("0.##")+" 秒":v[1]+" 次"));
   }
  }
  return sb.ToString();
 }




}}
