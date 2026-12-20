'use strict';
const {C,E,L,P,B}=DB,keys=Object.keys,$=id=>document.getElementById(id),main=$('body');
const tiers=['Bronze','Silver','Gold','Diamond','Legendary'],zh=['青铜','白银','黄金','钻石','传说'],size=['技能','小型','中型','大型'];
const heroes={Vanessa:'瓦内莎',Dooley:'杜利',Pygmalien:'皮格马利翁',Mak:'马克',Karnok:'卡诺克',Stelle:'斯黛尔',Jules:'朱尔斯',Hero8:'双龙',Common:'通用'};
const tabs=['卡牌图鉴','商店与事件','升级与任务','阵容推荐','对局复盘'];
let data={},stack=[],page={},callbacks=[],timer,hero='',day='',draft=[],fav=[],runs=null,report=null,sim=null,pending='',cache={},fail='';
const esc=x=>String(x==null?'':x).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const tile=(s,fn,cls='tile')=>'<button class="'+cls+'" data-i="'+(callbacks.push(fn)-1)+'">'+s+'</button>';
const btn=(s,fn,on=false)=>tile(esc(s),fn,on?'on':'');
const line=s=>'<div class="line">'+s+'</div>',grid=s=>'<div class="grid">'+s+'</div>',note=s=>'<p class="note">'+esc(s)+'</p>';
const tc=t=>'<strong class="'+t+'">'+zh[tiers.indexOf(t)]+'</strong>';
async function native(a,id){
 if(a==='close'){window.close();toast('可关闭此窗口或切回游戏');return}
 if(a==='save'){
 let next=fav.filter(x=>x!==id);if(next.length===fav.length)next.push(id);
 try{localStorage.setItem('fav',JSON.stringify(next))}catch{}
 receive('fav',next);return
 }
 try{
 let r=await fetch(a+(id==null?'':'?id='+encodeURIComponent(id)),{cache:'no-store',signal:AbortSignal.timeout(10000)});
 if(!r.ok)throw Error();let v=await r.json();if(!v)throw Error();
 if(a==='init'){v.fav=JSON.parse(localStorage.getItem('fav')||'[]');v.event=Number(location.hash.slice(1))||0}
 receive(a,v)
 }catch{if(a==='init'){receive('init',{event:Number(location.hash.slice(1))||0,fav:JSON.parse(localStorage.getItem('fav')||'[]')});toast('离线图鉴 · 打开游戏工具箱可读取本局')}else receive('error',null)}
}
function toast(t){$('toast').textContent=t;clearTimeout(timer);timer=setTimeout(()=>$('toast').textContent='',2400)}
function go(tab,extra={}){stack=[];page=Object.assign({tab},extra);draw()}
function select(values,current,name,fn){
 let n=callbacks.push(fn)-1;
 return '<select aria-label="'+esc(name)+'" data-n="'+n+'">'+(name?'<option value="">'+esc(name)+'</option>':'')+values.map(v=>'<option value="'+esc(v[0])+'" '+(String(v[0])===String(current)?'selected':'')+'>'+esc(v[1])+'</option>').join('')+'</select>'
}
document.addEventListener('change',e=>{if(e.target.tagName==='SELECT')callbacks[+e.target.dataset.n](e.target.value)});
function search(s){return '<input type="search" id="q" placeholder="'+s+'" value="'+esc(page.q)+'" autocomplete="off">'}
const pairs=o=>keys(o).map(k=>[k,o[k]]),hs=pairs(heroes),tn=tiers.map((x,i)=>[x,zh[i]]);
const fits=c=>!hero||c.h.includes(hero)||c.h.includes('Common');
const has=(x,q)=>!q||x.toLowerCase().includes(q.trim().toLowerCase());
function name(i){return C[i]?C[i].n:'未收录'}
function idOf(x){return (x.templateId||'').toLowerCase()}
function idsOf(arr){return (arr||[]).map(idOf).filter(i=>C[i]&&C[i].w)}
function width(a){return a.reduce((s,i)=>s+C[i].w,0)}
function unlocked(g){
 return !g.needSkill||((data.cards||[]).some(x=>idOf(x)===g.needSkill&&x.isSkill!==false)&&(!g.needDay||+data.day>=g.needDay))
}
function pool(e,conditions){
 let out=new Set();
 e.g.forEach(g=>{
  if(!unlocked(g)||(g.cond&&!conditions))return;
  if(day&&g.cond.split(' / ').some(s=>/^天数≥\d+$/.test(s)&&+day<+s.slice(3)))return;
  for(let i in g.p){
   let c=C[i];if(hero&&(g.hero===1&&!fits(c)||g.hero===-1&&c.h.includes(hero)))continue;
   if(!g.skip&&P[day]&&!g.p[i].split('').some(t=>P[day][tiers[+t]]>0))continue;
   out.add(i)
  }
 });return out
}
function upgrades(){return (data.candidates||[]).filter(x=>['UpgradeFuse','UpgradePedestal'].includes(x.candidateType))}
function delta(x){return (x>0?'+':'')+Math.round(x)}
function kt(x){return x==null||x<0?'未斩杀':(x/1000).toFixed(2)+'秒'}
function match(board,own){
 let counts={};own.forEach(i=>counts[i]=(counts[i]||0)+1);
 let missing=[],n=0;board.forEach(i=>{if(counts[i]>0){n++;counts[i]--}else missing.push(i)});
 return {missing,n,ratio:n/board.length}
}
function save(a){if(a.length){if(fav.length>=80&&!fav.includes(a.join()))return toast('收藏已满 80 组');native('save',a.join())}}
function stashIds(){
 let seen=new Set(),st=data.stash||{};
 return idsOf([...(data.candidates||[]).filter(x=>x.candidateType==='StashItem'),...(st.hints||[]),...(st.deployReminders||[]),...(st.currencyTrackers||[])].filter(x=>{
 if(!x.instanceId||!x.templateId||seen.has(x.instanceId))return false;seen.add(x.instanceId);return true
 }))
}
function request(a,id){if(pending)return;pending=a;fail='';native(a,id);draw(true)}
const shape14={"伤害": ["#f4523c", "Damage"], "护盾": ["#f5d021", "Shield"], "剧毒": ["#0ebe4e", "Poison"], "灼烧": ["#fb943e", "Burn"], "吸血": ["#b44177", "Lifesteal"], "治疗": ["#8fe930", "Health"], "再生": ["#8fe930", "Regen"], "冻结": ["#3ec8f8", "Freeze"], "加速": ["#00ebc3", "Haste"], "减速": ["#cda06e", "Slowness"], "充能": ["#00eac2", "Charge"], "弹药": ["#fb943e", "Ammo"], "冷却": ["#f7c792", "Cooldown"], "节奏": ["#b594ef", "Joy"], "暴击率": ["#f4523c", "CritChance"], "金币": ["#f5d021", "CoinBank"], "价值": ["#f5d021", "CoinBank"], "买价": ["#f5d021", "CoinBank"], "售价": ["#f5d021", "CoinBank"], "连发": ["#f7c792", "Multicast"]};
function statIcon(a){return '<span aria-hidden="true" class="nativeStat '+a[1]+'"></span>'}
function jewel(k,v){
 const a=shape14[k],u=k==='连发'?'×'+v:(k==='吸血'||k==='暴击率')&&!String(v).endsWith('%')?v+'%':v;
 return '<span class="jewel" data-stat="'+esc(k)+'" style="--ink:'+(a?a[0]:'#b39acf')+'" aria-label="'+esc(k+' '+v)+'" title="'+esc(k+' '+v)+'">'+(a?statIcon(a):esc(k))+'<b>'+esc(u)+'</b></span>'
}
function glyphs(a,full){
 const values={};
 for(let pair of a[0].split(/\s*·\s*/)){
  let [k,u]=pair.trim().split(/\s+/);if(!u)continue;
  if(u.endsWith('秒'))u=(Math.round(parseFloat(u)*100)/100)+'s';
  values[k]=u
 }
 let priority=Object.keys(shape14).filter(k=>!['冷却','连发','暴击率','买价','售价'].includes(k)).concat(['怒气','连发','暴击率','冷却','买价','售价']);
 if(!full)return ['伤害','护盾','剧毒','灼烧','治疗'].filter(k=>+values[k]>0&&(a[1]||'').split(' / ').some(s=>['造成','获得','施加',''].some(p=>s.startsWith(p+values[k]+k)))).slice(0,2).map(k=>jewel(k,values[k])).join('');
 for(let k of keys(values))if(!parseFloat(values[k])||values[k].includes('s')||k==='冷却')delete values[k];
 let order=priority.filter(k=>values[k]!=null&&(!full?!['买价','售价'].includes(k):true));
 if(full==='extra'){let shown=order.filter(k=>shape14[k]&&k!=='冷却'||['连发','暴击率','吸血'].includes(k));if(!shown.length&&order.includes('冷却'))shown.push('冷却');order=order.filter(k=>!shown.slice(0,3).includes(k));return [...order,...keys(values).filter(k=>!priority.includes(k))].map(k=>jewel(k,values[k])).join('')}if(!full&&order.length>1)order=order.filter(k=>k!=='冷却');if(full)order.push(...keys(values).filter(k=>!order.includes(k)));
 return order.map(k=>jewel(k,values[k])).join('')
}
function face(i,t,detail=false){
 let stats=glyphs(C[i].t[t],false);
 return pic(i)+(stats?'<span class="faceStats">'+stats+'</span>':'')
}
function faceText(v){
 return esc(v).replace(/([+]?\d+(?:[.]\d+)?%?枚?)?(伤害|护盾|剧毒|灼烧|治疗|再生|怒气|节奏|减速|加速|冻结|充能|吸血|金币|价值|武器|伙伴|食物|工具|暴击率)(\d+(?:\.\d+)?%?)?/g,(_,n,k,x)=>{
  const a=shape14[k],color=a?a[0]:'#abbfff';
  return '<span class="keyword" style="color:'+color+'">'+(a?statIcon(a):'')+_+'</span>'

 })
}
function questRows8(rows,held){
 const cards=[...(data.cards||[]),...(data.candidates||[]).filter(c=>c.candidateType==='StashItem')];
 return (rows||[]).map(([id,key,title,delta,target,reward])=>{
  if(!held.has(id))return '';
  const matches=cards.filter(c=>idOf(c)===id),c=matches.length===1?matches[0]:{};
  const n=[c,c.attributes,c.questProgress].filter(Boolean).map(x=>x[key]).find(x=>Number.isInteger(x)&&x>=0);
  if(n>=target)return '';
  const amount=n===undefined?'+'+delta+'　目标 '+target:n+'/'+target+' → '+Math.min(target,n+delta)+'/'+target;
  return '<p><b>'+esc(title)+'　'+esc(amount)+'</b><br>'+ (n+delta>=target?'本次达成　':'达标奖励　')+faceText(reward)+'</p>'
 }).join('')
}

function eventHints(i){
 let [groups,jobs,links]=DB.meta[i]||[[],{},{}],owned=new Set([...idsOf(data.cards),...stashIds()]);
 let text=groups.map(x=>x.replace('@',DB.days[day]?'第 '+day+' 天　'+DB.days[day]:'选择天数查看概率').replace('↓',!DB.days[day]||DB.days[day].trim()==='青铜 100%'?'':' · 以上为初始概率，生成的物品品质可能更低'));
 return (text.length?'<section><h3>物品品质概率</h3>'+text.map(x=>'<p>'+esc(x)+'</p>').join('')+'</section>':'')+
 questRows8(E[i].tasks8,owned)
}


let sheet=false,wait,detailId='',seq=0;
const regular=i=>!E[i].n.includes('[调试]')&&!E[i].n.includes('测试用');
const priority=(a,b)=>DB.order[a]-DB.order[b];
const all=keys(C).sort((a,b)=>priority(a,b)||Number(!!C[b].w)-Number(!!C[a].w)||C[a].n.localeCompare(C[b].n,'zh-CN'));
const merchant=keys(E).filter(k=>regular(k)&&E[k].shop&&E[k].g.length).sort((a,b)=>E[a].n.localeCompare(E[b].n,'zh-CN'));
const taglist=[...new Set(['武器','伙伴','工具','水生','科技','食物','地产',...all.reduce((a,i)=>a.concat(C[i].tags),[])])];
const groups=[
 
 ['战斗',{伤害:/伤害/,暴击:/暴击|暴伤/,护盾:/护盾/,治疗:/治疗|恢复生命/,再生:/再生/,生命上限:/最大生命|生命上限/,吸血:/吸血|生命偷取/,破坏:/摧毁|破坏/}],
 ['节奏',{加速:/加速/,减速:/减速/,充能:/充能/,多重释放:/连发|多重释放|多次施放|多重施放/,弹药:/弹药|装填/,飞行:/飞行|起飞/,冷却:/冷却/,相邻:/相邻/,左右位置:/左侧|右侧|最左|最右/}],
 ['成长',{金币:/金币|金钱/,收入:/收入/,价值:/价值|售价/,出售:/出售|卖出/,购买:/购买|买入/,经验:/经验/,附魔:/附魔/,升级:/升级|提升品质/,任务:/任务/,变形:/变形|变为|转化为/}]];
const effects={},sources={},rules=groups.flatMap(g=>Object.entries(g[1]));
for(const i of all){
 let c=C[i],txt=Object.values(c.t).flat().join(' ')+(c.q.length?' 任务 '+c.q.join(' '):'');
 const h=c.direct.concat(c.ref);
 effects[i]=[...new Set([...h,...rules.filter(([k,r])=>['破坏','多重释放','左右位置','购买','出售','附魔','升级','变形'].includes(k)&&r.test(txt)).map(r=>r[0])])];
 cache[i]=[c.n,c.en,c.tags,txt,effects[i]].join(' ').toLowerCase();
}
const alias={'火系':'灼烧','冰系':'冻结','毒系':'剧毒','冰冻':'冻结','中毒':'剧毒','燃烧':'灼烧','生命上限':'生命','多重释放':'连发'};
const matchText=i=>!page.q||page.q.trim().toLowerCase().split(/\s+/).every(x=>cache[i].includes(alias[x]||x));
const rawGroups=[['状态',['灼烧','冻结','剧毒','高温','霜冻','加速','减速','怒气','节奏']],['战斗',['伤害','暴击','护盾','治疗','再生','生命','吸血','充能','弹药','飞行','冷却','破坏','多重释放','抵挡摧毁','抵挡冻结','抵挡减速']],['成长',['任务','金币','收入','价值','经验','经济','等级','门票','包裹','不可出售','生成音符','左右位置','购买','出售','附魔','升级','变形']]];
const magicList=[...new Set(all.flatMap(i=>keys(C[i].ench)))];
function multi(key,title,opts){
 let active=page[key]||[];
 return line('<label>'+title+'</label>'+btn('全部',()=>set(key,[]),!active.length)+opts.map(x=>tile((shape14[x]?statIcon(shape14[x]):'')+esc(x),()=>set(key,active.includes(x)?active.filter(a=>a!==x):active.concat(x)),active.includes(x)?'on':'')).join(''))
}
let warm,detailBase=-1,prepared=[],lastKey='',lastRows;
const act=(s,f)=>tile(esc(s),f,'primary'),empty=s=>'<div class="empty">'+esc(s)+'</div>';
const pane=(l,r)=>'<article>'+l+'</article><aside>'+r+'</aside>',bar=s=>'<div class="bar">'+s+'</div>',scroll=s=>'<div class="scroll" id="scroll">'+s+'</div>',info=(s,a='')=>'<div class="info">'+s+'</div>'+(a?'<div class="actions">'+a+'</div>':'');
const split=(x,y)=>'<div class="split">'+x+y+'</div>',seg=s=>'<div class="seg">'+s+'</div>';
function set(k,x){page[k]=x;if(k==='w')page.kind='';page.i=0;page.sel='';page.preview='';draw()}
function push(o){page.pos=$('scroll')?$('scroll').scrollTop:0;stack.push(page);page=Object.assign({tab:page.tab},o);sheet=false;draw()}
function back9(){if(sheet){sheet=false;draw(true)}else if(stack.length){page=stack.pop();draw();if($('scroll'))$('scroll').scrollTop=page.pos||0}else native('close')}
$('back').onclick=back9;$('close').onclick=()=>native('close');
document.addEventListener('click',e=>{if(e.target===$('shade'))return back9();let el=e.target.closest('button[data-i]');if(el&&callbacks[+el.dataset.i])callbacks[+el.dataset.i]()});
function query(e){if(e.target.id!=='q'||e.isComposing)return;
 let p=page,el=e.target;p.q=el.value;p.i=0;p.sel='';clearTimeout(wait);
 wait=setTimeout(()=>{if(p!==page||!el.isConnected)return;let focused=document.activeElement===el,caret=el.selectionStart;draw();if(focused&&$('q')){$('q').focus();$('q').setSelectionRange(caret,caret)}},230)
}
document.addEventListener('input',query);document.addEventListener('compositionend',query);
function pic(i){if(DB.pics[i])return '<img class="art" loading="lazy" decoding="async" alt="'+esc((C[i]||E[i]||{}).n)+'" src="images/'+DB.pics[i]+'.webp">';return '<span class="fallback">'+esc(((C[i]||E[i]||{}).n||'◆')[0])+'</span>'}
function label(t){return '<span class="tag">'+esc(t)+'</span>'}
function choose(i,t){page.sel=i;page.preview=t||'';
 if(detailBase<0||sheet||!main.querySelector('.gallery'))return draw(true,true);
 callbacks.length=detailBase;
 main.querySelectorAll('.gallery .card').forEach(b=>{
 let k=b.dataset.card,sel=k===i,c=C[k],r=[sel?t:'',page.t,page.defaultTier,k===data.last?data.tier:'',...keys(c.t)].find(x=>c.t[x]);
 b.classList.toggle('chosen',sel);
 if(!b.classList.contains(r)){
  tiers.forEach(z=>b.classList.remove(z));b.classList.add(r);
  let stats=b.querySelector('.faceStats,.gem'),v=glyphs(c.t[r],false);
  if(stats)stats.outerHTML=v?'<span class="faceStats">'+v+'</span>':c.w?'<i class="gem"></i>':'';
 }
});
 main.querySelector('aside').innerHTML=inspect(i)}
function cardButton(i,fn,t,badge='',span=0){
 let c=C[i];if(!c)return '';
 let quality=(page.sel===i&&c.t[page.preview])?page.preview:c.t[t]?t:i===data.last&&c.t[data.tier]?data.tier:keys(c.t)[0];
 let w=span||c.w||1;
 return '<button data-card="'+i+'" aria-label="'+esc(c.n)+'" title="'+esc(c.n)+'" class="card '+quality+(page.sel===i?' chosen':'')+(c.w?'':' skill')+'" style="--span:'+w+'" data-i="'+(callbacks.push(fn)-1)+'">'+face(i,quality)+(badge?'<span class="badge">'+esc(badge)+'</span>':'')+'<span class="cap">'+esc(c.n)+'</span></button>'
}
function rowLink(i,title,sub,fn,on=false){
 return tile(pic(i)+'<div><b>'+esc(title)+'</b><small>'+esc(sub).split('\n').join('<br>')+'</small></div><em>›</em>',fn,'choice'+(on?' on':''))
}
function add(i){
 if(!C[i].w||width(draft)+C[i].w>10)return toast('草稿已没有足够空格');
 draft.push(i);toast('已加入 '+name(i));draw(true)
}
function inspect(i){
 if(!C[i])return info(empty('选择卡牌查看详情'));
 const c=C[i],ts=tiers.filter(t=>c.t[t]),t=[page.preview,page.t,page.defaultTier,i===data.last?data.tier:'',...ts].find(k=>c.t[k]);
 const parts=['卡面','附魔','升级'],mode=parts.includes(page.section)?page.section:'卡面';
 const selectPart=k=>{page.section=k;choose(i,t)};
 const top='<div class="atlasHead"><div class="atlasTitle"><h2>'+esc(c.n)+'</h2><small>'+esc(c.h.map(x=>heroes[x]||x).join(' · '))+'</small></div>'+
 '<div class="quality">'+ts.map(k=>tile(zh[tiers.indexOf(k)],()=>choose(i,k),k+(k===t?' active':''))).join('')+'</div>'+
 '<div class="atlasTabs">'+parts.map(k=>btn(k,()=>selectPart(k),k===mode)).join('')+'</div></div>';
 const effect=x=>x[1].split(' / ').filter(Boolean).map(v=>'<p>'+faceText(v)+'</p>').join('');
 let body='';
 if(mode==='卡面'){
  body='<div class="faceRow '+t+'"><div class="realArt w'+c.w+'">'+(c.w?face(i,t,true):pic(i))+'</div><div class="attributes">'+[size[c.w],...new Set(c.tags.map(x=>x==="水生"?"水系":x))].map(label).join('')+'</div></div>'+
   '<div class="chips">'+glyphs(c.t[t],c.w?'extra':true)+'</div><div class="atlasText">'+effect(c.t[t])+'</div>';
  if(page.tab===2&&page.mode==='quest')body+=c.q.map((q,j)=>'<p>阶段 '+(j+1)+'　'+faceText(q)+'</p>').join('');
  if(upgrades().some(x=>idOf(x)===i))body+=line(act('查看模拟收益',()=>go(2,{mode:'sim'})));
  const src=sources[i]||(sources[i]=keys(E).filter(k=>regular(k)&&E[k].g.some(g=>g.p[i])).sort((a,b)=>priority(a,b)||Number(E[b].shop)-Number(E[a].shop)));
  if(src.length)body+='<details class="origins"><summary>获取途径　'+src.length+'</summary>'+src.map(k=>rowLink(k,E[k].n,E[k].shop?'商人货池':'事件奖励',()=>push({event:k,sel:i}))).join('')+'</details>';
 }else if(mode==='附魔'){
  const palette={沉重:'#cda06e',毒素:'#0ebe4e',寒冰:'#3ec8f8',炽焰:'#fb943e',闪亮:'#fff',致命:'#f4523c',辉耀:'#a5ff82',黑曜石:'#b44177',黄金:'#f5d021',疾速:'#00eac2',迅捷:'#00eac2',回复:'#8fe930',长青:'#8fe930',护盾:'#f5d021'};
  let opts=keys(c.ench);if(opts.includes(page.magic))opts=[page.magic,...opts.filter(k=>k!==page.magic)];
  body=opts.map(k=>{let name=k.split('·')[0],txt=c.ench[k][t]||Object.values(c.ench[k])[0];return '<div class="enchantRow"><strong style="color:'+(palette[name]||'#ffdb90')+'">'+esc(name)+'</strong><div>'+faceText(txt)+'</div></div>'}).join('')||empty('当前卡牌没有可用附魔');
 }else{
  const rest=ts.slice(ts.indexOf(t));
  body=rest.map((r,j)=>{
   let attr=c.t[r][0].split(/\s*·\s*/).filter(Boolean),prev=j?c.t[rest[j-1]][0].split(/\s*·\s*/):[];
   let chips=attr.filter(v=>!prev.includes(v)).map(v=>{const [k,n]=v.split(' ');return n?jewel(k,n):''}).join('');
   return '<div class="tierRow '+r+'"><b>'+tc(r)+'</b> <small>'+(j===0?'当前品质':j===1?'下一品质':'')+'</small><div class="chips">'+chips+'</div>'+(!j||c.t[r][1]!==c.t[rest[j-1]][1]?effect(c.t[r]):chips?'':note('基础效果不变'))+'</div>';
  }).join('')+(rest.length===1?note('已是最高品质'):'');
 }
 return top+'<div class="info atlasBody" data-mode="'+mode+'">'+body+'</div>'+(c.w?'<div class="actions">'+act('加入草稿',()=>add(i))+btn('草稿 '+width(draft)+'/10',()=>go(3,{mode:'draft'}))+'</div>':'');
}
function context(){return select(hs,hero,'全部英雄',v=>{hero=v;set('i',0)})+select(keys(P).map(x=>[x,'第 '+x+' 天']),day,'不限天数',v=>{day=v;set('i',0)})}
function reset(){hero='';day='';let e=page.event;page={tab:page.tab,event:e,picker:page.picker};draw()}
function openFilter(){sheet=true;draw(true)}
function filters(){
 let pick=(k,n,vs)=>line('<label>'+n+'</label>'+btn('全部',()=>set(k,''),!page[k])+vs.map(([v,l])=>btn(l,()=>set(k,v),page[k]===v)).join(''));
 return '<div class="sheet">'+bar('<h3>筛选卡牌</h3>'+btn('重置',reset)+act('查看 '+seq+' 项',back9))+'<div class="scroll">'+note('多选需同时满足。状态按游戏标签区分，高温与灼烧、霜冻与冻结分别筛选。')+
 multi('状态','状态',rawGroups[0][1])+pick('scope','匹配范围',[['direct','自身效果'],['ref','关联条件']])+multi('类型','类型',taglist)+
 line('<label>附魔</label>'+select(magicList.map(x=>[x,x]),page.magic,'全部附魔',v=>{page.enchant=undefined;set('magic',v)}))+
 rawGroups.slice(1).map(([k,o])=>multi(k,k,o)).join('')+
 line('<label>英雄 / 天数</label>'+context()+btn('跟随本局',()=>{hero=heroes[data.hero]?data.hero:'';day=P[data.day]?String(data.day):'';set('i',0)}))+
 pick('t','可用品质',tn)+pick('w','体型',size.map((x,j)=>[String(j),x]))+
 (page.event?'':line('<label>来源</label>'+select(merchant.map(i=>[i,E[i].n]),page.src,'全部商人',v=>set('src',v))))+
 note('天数影响商人供货，固定品质组按自身规则显示。')+'</div></div>'
}
function rowsFor(ids,slots){
 let rows=[],row=[],used=0;
 ids.forEach(i=>{let w=C[i].w||1;if(used+w>slots){rows.push(row);row=[];used=0}
  if(rows.length){let prev=rows[rows.length-1],space=slots-prev.reduce((v,k)=>v+(C[k].w||1),0);if(space>=w){prev.push(i);return}}
  row.push(i);used+=w});
 if(row.length)rows.push(row);return rows
}
function gallery(ids,top,custom){
 seq=ids.length;
 let W=Math.floor(innerWidth*(innerWidth<innerHeight?1:innerWidth<=900?.64:.65))-30;
 let compact=innerHeight<400&&!page.event&&!page.src;
let avail=Math.max(106,innerHeight*(innerWidth<innerHeight?.59:1)-(compact?156:innerHeight<=440?197:219));
let n=Math.max(1,Math.round(avail/142));if(innerHeight>=280)n=Math.max(2,n);
let ch=Math.max(compact?104:82,Math.floor((avail-7*(n-1))/n));
let slots=Math.max(4,Math.min(18,Math.round((W+7)/(ch*.50+7))));
let rows=rowsFor(ids,slots),total=Math.ceil(rows.length/n)||1;
 if(page.sel&&ids.includes(page.sel)&&page.i==null)page.i=Math.floor(rows.findIndex(row=>row.includes(page.sel))/n);
 page.i=Math.min(page.i||0,total-1);
 let visible=rows.slice(n*page.i,n*(page.i+1));
 if(!visible.some(row=>row.includes(page.sel))){page.sel=visible.length?visible[0][0]:'';page.preview=''}
 let tiles='<div class="gallery'+(innerHeight<400&&!page.event&&!page.src?' tight':'')+'" style="--slots:'+slots+';--ch:'+ch+'px">'+visible.map(row=>'<div class="row">'+row.map(i=>cardButton(i,()=>choose(i),page.t||page.defaultTier)).join('')+'</div>').join('')+'</div>';
 let turn=k=>{page.i=(page.i+k+total)%total;page.sel='';draw()};
 let foot='<div class="pager">'+(total>1?btn('‹ 上页',()=>turn(-1)):'')+'<small>'+ids.length+' 项　'+(total>1?(page.i+1)+' / '+total:'')+'</small>'+(total>1?btn('下页 ›',()=>turn(1)):'')+'</div>';
 if(ids.length&&!custom&&!sheet){
  detailBase=callbacks.length;
  const next=rows.slice(n*(page.i+1),n*(page.i+2)).flat();
  clearTimeout(warm);
  warm=setTimeout(()=>{prepared=next.map(i=>{let im=new Image();im.decoding='async';im.src='images/'+DB.pics[i]+'.webp';return im})},150)
 }
 return pane(top+scroll(ids.length?tiles:empty('没有匹配的卡牌')+btn('清空筛选',reset))+foot,custom?custom():inspect(page.sel))
}
function catalog(){
 let source=E[page.event||page.src],group=page.group;page.defaultTier='';
 let valid=source?pool(group?{g:source.g.filter(g=>g.cond===group)}:source,page.cond):null;
 let selected=['类型',...rawGroups.map(g=>g[0])].flatMap(k=>page[k]||[]);
 let filtersActive=[page.t,page.w,page.src,hero,page.magic,page.scope,...selected].filter(Boolean).length;
 let key=JSON.stringify([page.event,page.src,group,page.cond,hero,day,page.kind,page.w,page.t,page.q,page.magic,page.scope,selected]);
 let ids;if(key===lastKey)ids=lastRows;else{ ids=all.filter(i=>{
  let c=C[i];
  return (!valid||valid.has(i))&&(source||fits(c))&&(!page.kind||(page.kind==='skill'?!c.w:c.w))&&(!page.w||String(c.w)===page.w)&&(!page.t||c.t[page.t])&&(!page.magic||c.ench[page.magic])&&selected.every(x=>taglist.includes(x)?c.tags.includes(x):(page.scope&&rawGroups[0][1].includes(x)?c[page.scope]:effects[i]).includes(x))&&matchText(i)
 });
 if(hero&&!source)ids.sort((a,b)=>priority(a,b)||Number(C[b].h.includes(hero))-Number(C[a].h.includes(hero)));
 lastKey=key;lastRows=ids}
 let top=bar(search('搜名称、效果、词条')+act('筛选'+(filtersActive?' · '+filtersActive:''),openFilter)+btn('重置',reset));
 if(!source&&innerHeight<400){
  top=bar(search('搜卡牌或效果')+select([['item','物品'],['skill','技能']],page.kind,'全部',v=>{page.w='';set('kind',v)})+act('筛选'+(filtersActive?' · '+filtersActive:''),openFilter)+btn('重置',reset));
 }else if(source){
  let cond=[...new Set(source.g.filter(unlocked).map(g=>g.cond).filter(Boolean))];
  top+=bar(seg(btn(source.n+' ›',()=>push({detailEvent:page.event||page.src}))+context()+(cond.length?select(cond.map(k=>[k,k]).concat([['all','含已满足条件的商品']]),group||(page.cond?'all':''),'常规货池',v=>{page.cond=v==='all';set('group',page.cond?'':v)}):'')));
  let fixed=[...new Set(source.g.reduce((v,g)=>v.concat(g.f),[]))];page.defaultTier=fixed.length===1?fixed[0]:'';
  if(page.t)page.defaultTier=page.t
 }else{
  top+=bar(seg([['','全部'],['item','物品'],['skill','技能']].map(([k,l])=>btn(l,()=>{page.w='';set('kind',k)},(page.kind||'')===k)).join('')+select(hs,hero,'全英雄',v=>{hero=v;set('i',0)})+select(tn,page.t,'品质',v=>set('t',v))+(selected.length?btn(selected.join(' · '),openFilter):'')+(C[data.last]?btn('最近查看',()=>{hero='';go(0,{sel:data.last})}):'')))
 }
 return gallery(ids,top)
}
function candidateSummary(options,rule){
 const n=options.length,cap=rule[2],live=data.liveRules15&&hero&&hero===data.hero&&Number(day)===Number(data.day);
 const met=live&&options.every(o=>o[7]===1||o[7]===-1)?options.filter(o=>o[7]===1).length:-1;
 let text='共 '+n+' 项候选';
 if(met===0)return text+'，目前没有符合条件的选项';
 const limited=cap>0&&(met<0?n:met)>cap;
 if(met>0&&met<n)text+='，符合条件 '+met+' 项';
 else if(met===n&&limited)text+='，全部符合条件';
 if(limited){
  const how={Sequential:'按顺序取前 ',Random:'随机出现 ',Mixed:'按组依次抽取，部分组内随机，最多 '};
  text+='，'+(met<0?'从符合条件的选项中':'')+(how[rule[0]]||'最多出现 ')+cap+' 项'
 }else if(met<0)text+='，仅限符合条件的选项';
 return text+(rule[3]?'，可多选':'，可选 1 项')
}
function eventDetail(i){
 let e=E[i];
 if(!e)return info(empty('请选择事件'));
 let rule=(data.rules11||{})[i];
 if(i==='3212ade4-8e23-49cd-b9b5-f729280ba0b5' && Number(day)>0){
 const at=Math.min(10,Number(day));
 let list=e.choices.filter((v,n)=>n===0||Math.ceil(n/2)===at);
 e={...e,choices:list};rule=['Sequential',[1,1,1],3,false];
 }

 let options=e.o.filter(o=>!o[4]||!o[4].length||fits({h:o[4]})),conditions=[...new Set(e.g.filter(unlocked).map(g=>g.cond).filter(Boolean))];
 if(e.choices&&e.choices.length&&!e.shop){
 let owned=new Set([...idsOf(data.cards),...stashIds()]);
 options=e.choices.filter(o=>!hero||!o[2].length||o[2].includes('Common')||o[2].includes(hero)).map(o=>[o[0]+(rule&&rule[1][e.choices.indexOf(o)]===0?'（待确认）':''),o[1]+(o[4]&&DB.days[day]?'（'+DB.days[day]+'）':''),((e.o.find(x=>x[0]===o[0])||[])[2]||[]),'',[],rule?rule[1][e.choices.indexOf(o)]<0:o[3].some(x=>!owned.has(x)),o[5]?questRows8(o[5],owned):null,rule?rule[1][e.choices.indexOf(o)]:0,rule&&rule[4]&&rule[4][e.choices.indexOf(o)]||'']).filter(o=>!(o[5]&&o[6]!==null))
 }
 let s='<div class="lead event">'+pic(i)+'<div><h2>'+esc(e.n)+'</h2>'+faceText(e.d)+'</div></div>'+line(e.r.filter(t=>!rule||!/^(至多 *[0-9]+ *项|单选|可多选|多选)$/.test(t)).map(label).join(''))+(e.cond?note('另有选择要求'):'');

 s+=eventHints(i);
 if(e.next.length)s+='<h3>后续遭遇</h3>'+e.next.map(x=>esc(x)).join('<br>');
 if(e.g.length){
  let fixed=[...new Set(e.g.reduce((v,g)=>v.concat(g.f),[]))];
  s+='<section><h3>候选货池 · '+pool(e,false).size+' 项</h3>'+(fixed.length?'指定组　'+fixed.map(tc).join(' '):'')+note('仅供参考，实际刷新受模式与条件影响。')+'</section>'
 }
 if(e.g.length){
  let seen=0,ids=[];
  for(let k of pool(e,false)){if(seen+(C[k].w||1)>5)continue;ids.push(k);seen+=C[k].w||1;if(seen===5)break}
  if(ids.length)s+='<h3>候选示例</h3><div class="row" style="--slots:5;--ch:85px">'+ids.map(k=>cardButton(k,()=>push({event:i,sel:k}),e.g[0].f[0])).join('')+'</div>'
 }
 if(conditions.length)s+='<h3>额外供货条件</h3>'+conditions.map(c=>line(btn(c,()=>push({event:i,group:c})))).join('');
 const mix52=DB.groups52[i];
 if(mix52)s+='<h3>'+esc(mix52.heading)+'</h3><section>'+esc(mix52.text).split('\n').join('<br>')+'</section>';
 if(options.length)s+=(mix52?'<h3>'+esc(mix52.options)+'</h3>':i==='af395a8a-f327-4ebf-96a3-58f6016976b7'?'':rule?note(candidateSummary(options,rule)):'<h3>可能选项 · '+options.length+'</h3>')+options.map(o=>o[8]&&o[7]===1?'<section><b>'+esc(o[0])+' ✓</b><p>'+faceText(o[1]).split('\n').join('<br>')+'</p><small style="color:#bcebc9">'+esc(o[8])+'</small>'+(o[6]||'')+(o[2].length?'<em>→ '+esc(o[2].join(' / '))+'</em>':'')+'</section>':o[6]!=null?'<section><b>'+esc(o[0])+'</b><p>'+faceText(o[1]).split('\n').join('<br>')+'</p>'+o[6]+'</section>':o[5]?'<div class="dim15">'+esc(o[0])+'<br>'+faceText(o[1]).split('\n').join('<br>')+'</div>':DB.links[o[0]]&&DB.pics[DB.links[o[0]]]?rowLink(DB.links[o[0]],o[0],[o[1],o[3],o[2].join(' / ')].filter(Boolean).join(' · '),()=>{const id=DB.links[o[0]];if(E[id])push({event:id});else if(C[id])push({card:id});else toast(o[1]||o[0])}):'<section><b>'+esc(o[0])+'</b><p>'+faceText(o[1]).split('\n').join('<br>')+'</p>'+note(o[3]||'')+(o[2].length?'<em>→ '+esc(o[2].join(' / '))+'</em>':'')+'</section>').join('');
 return info(s,e.g.length?act('查看候选卡图 ›',()=>push({event:i})):'')
}
let counts13=new WeakMap(),countKey13='';
function merchantCount(e){
 const k=hero+'|'+day;
 if(k!==countKey13){counts13=new WeakMap();countKey13=k}
 if(!counts13.has(e))counts13.set(e,pool(e,false).size);
 return counts13.get(e)
}
function events(){
 let a=keys(E).filter(i=>(regular(i)||i===page.detailEvent)&&(!page.shop||(page.shop==='yes'?E[i].shop:!E[i].shop))&&has(E[i].n+E[i].d,page.q)).sort((a,b)=>priority(a,b)||Number(E[b].shop)-Number(E[a].shop)||E[a].n.localeCompare(E[b].n,'zh-CN'));
 let chosen=page.detailEvent||page.sel;if(!a.includes(chosen))chosen=a[0];
 let top=bar(btn('升级与任务',()=>push({tab:2}))+search('搜索商人或事件')+select([['yes','只看商人'],['no','只看事件']],page.shop,'全部',v=>set('shop',v)))+bar(context()+'<small>'+a.length+' 项</small>');
 let i=page.i||0,subset=a.slice(i,i+30);
 if(!subset.includes(chosen)&&page.detailEvent){i=Math.floor(a.indexOf(chosen)/30)*30;subset=a.slice(i,i+30)}
 let cards=subset.map(k=>rowLink(k,E[k].n,E[k].shop?'商人 · '+merchantCount(E[k])+' 项':DB.groups52[k]?DB.groups52[k].heading:E[k].o.length?E[k].o.length+' 个选项':'事件',()=>{page.detailEvent='';page.i=i;choose(k)},chosen===k)).join('');
 return pane(top+scroll('<div class="events">'+cards+'</div>')+bar((i>0?btn('上一页',()=>{page.detailEvent='';page.i=i-30;page.sel=a[i-30];draw()}):'')+'<span class="fill"></span>'+(i+30<a.length?btn('下一页',()=>{page.detailEvent='';page.i=i+30;page.sel=a[i+30];draw()}):'')),eventDetail(chosen))
}
function modes(options,mode){return bar(seg(options.map(([k,s])=>btn(s,()=>set('mode',k),mode===k)).join('')))}
function rewards(){
 let mode=page.mode||'level',top=modes([['level','升级奖励'],['quest','物品任务'],['sim','升级模拟']],mode);
 if(mode==='quest')return gallery(all.filter(i=>C[i].q.length&&has(name(i)+C[i].q,page.q)),top+bar(search('搜索物品任务')));
 if(mode==='sim'){
  let a=upgrades(),body='';
  a.forEach(x=>{
   let n=data.candidates.indexOf(x),i=idOf(x);
   body+=rowLink(i,x.name||name(i),x.candidateType==='UpgradeFuse'?'点此模拟合成':'自动选择目标',()=>{page.sel=i;request('sim',n)});
   if(x.candidateType==='UpgradePedestal'){
    body+='<h3>指定升级目标</h3>'+grid((data.cards||[]).map((c,j)=>c.isSkill?'':rowLink(idOf(c),name(idOf(c)),'模拟此物品',()=>{page.sel=idOf(c);request('sim',n+'_'+j)})).join(''))
   }
  });
  let result=sim?'<h2>'+esc(sim.candidateName)+'</h2><section class="effect">伤害　<b>'+delta(sim.deltaDamage)+'</b><br>防御　<em>'+delta(sim.deltaDefense)+'</em><br>斩杀　'+kt(sim.baselineKillTimeMs)+' → '+kt(sim.previewKillTimeMs)+'</section>'+note(sim.actionNote||sim.summary||'')+note('无法升阶时可能改选目标，请核对实际模拟物品。'):'';
  return pane(top+scroll(body||empty('遇到可合成的物品或升级台后，可在这里模拟收益。')+line(btn('查看当前阵容',()=>go(3)))),info('<h3>30 秒军师模拟</h3>'+(pending?note('计算中…'):result||note('从左侧选择升级目标，查看伤害、防御和斩杀时间变化。'))+(page.sel&&C[page.sel]?btn('查看各品质',()=>push({card:page.sel})):'')))
 }
 let level=+page.level||1,[hp,opts]=L[level],v=opts.find(x=>x[0]===page.sel)||opts[0];
 let step=n=>{page.sel='';set('level',Math.max(1,Math.min(30,level+n)))};
 let entries=opts.map(x=>rowLink(x[0],x[1],[x[2],x[3]].filter(Boolean).join(' · '),()=>choose(x[0]),v===x)).join('');
 return pane(top+bar(btn('‹',()=>step(-1))+select(keys(L).map(k=>[k,'等级 '+k]),level,'',v=>set('level',v))+btn('›',()=>step(1))+'<em>生命 +'+esc(hp)+'</em>')+scroll('<h3>可能奖励 · '+opts.length+'</h3>'+entries),v&&E[v[0]]?eventDetail(v[0]):v&&C[v[0]]?inspect(v[0]):info(v?'<div class="lead event">'+pic(v[0])+'<div><h2>'+esc(v[1])+'</h2>'+label('等级 '+level)+'</div></div><section class="effect">'+esc(v[2])+'</section>'+note(v[3]||'按本局可选奖励为准。'):empty('该等级没有固定奖励')))
}
function strip(a,missing=[],tiersFor=[],action=null){
 let left=missing.slice();
 return '<div class="lineup">'+a.map((i,j)=>{
  let idx=left.indexOf(i),lack=idx>=0;if(lack)left.splice(idx,1);
  return cardButton(i,()=>action?action(i,j):choose(i,tiersFor[j]),tiersFor[j],lack?'缺':'')
 }).join('')+'</div>'
}
function lineup(a,title,missing=[],isFav=false){
 let key=a.join(),marked=fav.includes(key);
 return '<section>'+split('<b>'+esc(title)+'</b>',btn(marked?'取消收藏':'收藏',()=>save(a)))+strip(a,missing)+
 split('<small>'+(missing.length?'缺少 '+esc(missing.map(name).join('、')):isFav?'占用 '+width(a)+' 格':'物品齐全')+'</small>',btn('放入草稿',()=>{draft=a.slice();set('mode','draft')}))+'</section>'
}
function builds(){
 let mode=page.mode||'board',owned=idsOf(data.cards),stash=stashIds(),shop=idsOf((data.candidates||[]).filter(x=>['ShopItem','UpgradeFuse'].includes(x.candidateType)));
 let own=({board:owned,stash,shop,draft})[mode]||[],h=page.h||data.hero;
 let top=modes([['board','当前阵容'],['stash','仓库'],['shop','商店'],['draft','草稿 '+width(draft)+'/10'],['fav','收藏 '+fav.length]],mode);
 let body='',first=own[0];
 if(mode==='fav'){
  if(fav.length)first=fav[0].split(',')[0];
  body=note('收藏保存在本机，按物品顺序记录。')+(fav.map((s,i)=>lineup(s.split(','),'收藏阵容 '+(i+1),[],true)).join('')||empty('点击阵容旁的收藏按钮，即可在这里查看。'))
 }else{
  top+=bar(select(keys(B).map(x=>[x,heroes[x]||x]),h,'推荐英雄',x=>set('h',x))+'<span class="fill"></span>'+btn('草稿选牌',()=>push({picker:true,kind:'item'}))+(own.length&&width(own)<=10?btn(fav.includes(own.join())?'取消收藏':'收藏组合',()=>save(own)):''));
  let cards=(data.cards||[]).filter(x=>C[idOf(x)]&&C[idOf(x)].w),skills=(data.cards||[]).filter(x=>C[idOf(x)]&&!C[idOf(x)].w);
  if(mode==='stash')body+=note('展示军师仓库提示中可识别的物品。');
  if(mode==='draft')body+=note('点卡牌查看详情，使用下方按钮调整次序。');
  if(own.length){
   let chunks=[],row=[];for(let i of own){if(width(row)+C[i].w>10){chunks.push(row);row=[]}row.push(i)}chunks.push(row);
   body+=chunks.map(r=>strip(r,[],mode==='board'?cards.map(c=>c.tier):[],mode==='draft'?(i,j)=>{page.j=j;choose(i)}:null)).join('');
   if(mode==='draft'){
    let j=Math.min(page.j||0,own.length-1);
    function move(n){if(j+n<0||j+n>=draft.length)return;draft.splice(j+n,0,draft.splice(j,1)[0]);page.j=j+n;choose(draft[j+n])}
    body+=line(label((j+1)+' · '+name(own[j]))+btn('← 左移',()=>move(-1))+btn('右移 →',()=>move(1))+btn('移除',()=>{draft.splice(j,1);page.j=0;page.sel='';draw()}))
   }
  }else body+=empty(mode==='draft'?'草稿为空，在图鉴中选择物品加入。':'暂未读取到物品，可在图鉴中手动搭配。');
  if(mode==='board'&&skills.length)body+=line(skills.map(x=>tile(pic(idOf(x)),()=>choose(idOf(x),x.tier),'mini')).join(''));
  if(own.length&&B[h]){
   let set9=new Set(),hits=[];
   B[h].forEach(([d,a])=>{let k=a.join();if(set9.has(k))return;set9.add(k);let m=match(a,own);if(m.n)hits.push({a,m,d})});
   hits.sort((a,b)=>b.m.n-a.m.n||b.m.ratio-a.m.ratio);
   body+='<h3>相似阵容</h3>'+note('随包九胜样本 · 按匹配件数和覆盖率排序，角标「缺」表示尚未匹配。')+(hits.slice(0,8).map(x=>lineup(x.a,'第 '+x.d+' 天　匹配 '+x.m.n+'/'+x.a.length+' 件',x.m.missing)).join('')||empty('该英雄暂无匹配样本'))
  }else if(!B[h])body+=note('选择英雄后可按物品匹配阵容。')
 }
 return pane(top+scroll(body),inspect(page.sel||first))
}
function historyPage(){
 if(page.detail&&report){
  let days=report.days||[];if(!days.length)return pane(scroll(empty('本局没有逐日战报。')),info(btn('返回',back9)));
  let d=days[page.d==null?days.length-1:+page.d],side=page.side||'player',board=d[side+'Board']||{};
  let rows=(d.cardStats||[]).filter(c=>c.side===side).sort((a,b)=>b.damage-a.damage),total=rows.reduce((s,x)=>s+(x.damage||0),0);
  let items=(board.items||[]).slice().sort((a,b)=>a.socket-b.socket),a=idsOf(items);
  let top=bar(select(days.map((x,i)=>[i,'第 '+x.day+' 天 · '+x.combatType+' · '+({win:'胜',lose:'负',draw:'平'}[x.result]||'—')]),page.d==null?days.length-1:page.d,'',v=>set('d',v))+btn('我方',()=>set('side','player'),side==='player')+btn('对手',()=>set('side','opponent'),side==='opponent'));
  let body=split('<h3>'+esc(d.opponentName)+' · '+(d.durationMs/1000).toFixed(1)+' 秒</h3>',a.length&&a.length===items.length?btn(fav.includes(a.join())?'取消收藏':'收藏物品',()=>save(a)):'')+strip(a,[],items.filter(x=>C[idOf(x)]).map(c=>c.tier))+
  line((board.skills||[]).map(c=>tile(pic(idOf(c)),()=>choose(idOf(c),c.tier),'mini')).join(''))+
  '<h3>单卡贡献 · '+Math.round(total)+' 伤害</h3>'+note(rows.length?'按已归属伤害计算。灼烧、剧毒为施加量。':'本局没有逐卡明细。');
  body+=rows.map(x=>{let i=idOf(x),pct=total?100*(x.damage||0)/total:0;
   return tile(pic(i)+'<div><b>'+esc(C[i]?name(i):x.name)+'</b>　'+Math.round(x.damage||0)+' 伤害　'+pct.toFixed(1)+'%<div class="track"><i style="width:'+pct+'%"></i></div><small>防御 '+Math.round(x.defense||0)+' · 触发 '+(x.castCount||0)+' 次 · 护盾 '+Math.round(x.shield||0)+' · 治疗 '+Math.round(x.heal||0)+' · 再生 '+Math.round(x.regenApplied||0)+' · 灼烧 '+Math.round(x.burnApplied||0)+' · 剧毒 '+Math.round(x.poisonApplied||0)+'</small></div>',()=>choose(i,x.tier),'choice')
  }).join('');
  return pane(top+scroll(body),inspect(page.sel||a[0]))
 }
 let top=bar(act(runs?'刷新对局':'读取近期对局',()=>request('history'))+'<small>本账号 · 最多 60 局</small>');
 let side=info('<h2>对局复盘</h2>'+note('选择左侧对局，再按天切换双方阵容。点击卡图可核对卡牌效果和来源。'));
 if(!runs||!runs.length)return pane(top+scroll(empty(runs?'暂无可复盘的对局。':'点击上方按钮，从本地服务读取对局记录。')),side);
 const filter=(k,t)=>select([...new Set(runs.map(r=>r[k]).filter(Boolean))].map(x=>[x,heroes[x]||({Ranked:'排位',Normal:'普通'}[x])||x]),page[k],t,v=>set(k,v));
 return pane(top+bar(filter('hero','所有英雄')+filter('playMode','对局')+filter('modeZh','模式'))+scroll(runs.filter(x=>['hero','playMode','modeZh'].every(k=>!page[k]||page[k]===x[k])).map(x=>rowLink('',(x.heroZh||x.hero)+' · '+x.victories+' 胜 '+x.defeats+' 负',[x.modeZh,x.playMode,'第 '+x.day+' 天',(x.savedAt||'').slice(0,10)].join(' · '),()=>request('report',x.runId))).join('')),side)
}
function draw(keep=false,renew=false){
 let pos=keep&&$('scroll')?$('scroll').scrollTop:0,right=keep&&!renew&&document.querySelector('.info')?document.querySelector('.info').scrollTop:0;
 let offset=keep&&document.querySelector('.seg')?document.querySelector('.seg').scrollLeft:0;
 let f=sheet&&document.querySelector('.sheet .scroll')?document.querySelector('.sheet .scroll').scrollTop:0;
 detailBase=-1;clearTimeout(warm);callbacks=[];$('tabs').innerHTML=tabs.map((t,i)=>i===2?'':btn(t,()=>{sheet=false;go(i)},i===page.tab||i===1&&page.tab===2)).join('');$('back').disabled=!stack.length&&!sheet;
 if(page.event&&E[page.event]&&!E[page.event].g.length){page.detailEvent=page.event;page.event=''}
 let html=page.card?pane(scroll(btn('‹ 返回',back9)),inspect(page.card)):page.event||page.picker?catalog():page.detailEvent?events():[catalog,events,rewards,builds,historyPage][page.tab]();
 main.innerHTML=html;
 if(pending||fail){let a=main.querySelector('article');a.insertAdjacentHTML('afterbegin',bar(note(pending?'正在读取本地服务…':fail)))}
 $('shade').innerHTML=sheet?filters():'';
 if($('scroll'))$('scroll').scrollTop=pos;
 if(document.querySelector('.info'))document.querySelector('.info').scrollTop=right;
 if(document.querySelector('.seg'))document.querySelector('.seg').scrollLeft=offset;
 if(sheet)document.querySelector('.sheet .scroll').scrollTop=f;
}
let resizeTimer;window.addEventListener('resize',()=>{if(document.activeElement===$('q'))return;clearTimeout(resizeTimer);resizeTimer=setTimeout(()=>{if(page.tab!=null)draw(true)},140)})


function receive(a,v){
 let before=pending;pending='';fail='';
 if(a==='init'){
  counts13=new WeakMap();data=v;hero=heroes[v.hero]?v.hero:'';day=P[v.day]?String(v.day):'';
  fav=(v.fav||[]).filter(s=>s.split(',').every(i=>C[i]));
  go([0,1,2,3,4].includes(+v.event)?+v.event:0);return

 }
 if(a==='fav'){pending=before;fav=v.filter(s=>s.split(',').every(i=>C[i]));toast('本机收藏已更新')}
 else if(a==='history')runs=v.runs||[];
 else if(a==='report'){report=v;if(page.tab===4)return push({detail:true})}
 else if(a==='sim'&&v.ok&&['UpgradeFuse','UpgradePedestal'].includes(v.actionKind||v.candidateType)){sim=v;toast('模拟完成')}
 else{fail='本地服务暂未返回可用数据，请返回游戏确认登录和当前选项后重试。';toast(fail);if(before==='sim')sim=null}
 draw(true)
}




document.addEventListener('keydown',e=>{if(e.key==='Escape'&&(sheet||stack.length)){e.preventDefault();back9()}});
$('refresh').onclick=()=>{location.hash=String(page.tab||0);native('init')};
native('init');
