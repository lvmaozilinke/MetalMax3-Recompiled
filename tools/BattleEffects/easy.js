const actors=/*ACTORS*/[],simple=()=>document.body.classList.contains('simple');
let source=6;
const art=()=>actors[+$('look').value]||actors[0];
const originalPose=()=>+skills[$('what').value][1];
const actorNames=['主角','男猎人','男机械师','男士兵','男护士','男摔跤手','男艺术家','女猎人','女机械师','女士兵','女护士','女摔跤手','女艺术家','主角变身'];
const jobs=['hunter','mechanic','soldier','nurse','wrestler','artist'];
const looks=['hero-00',...jobs.map(j=>j+'-00'),...jobs.map(j=>j+'-01'),'hero-01'];
function actionName(){
 if(!project.actionType)return project.name;
 const suffix=project.actionType==='skill'?'skill-'+String(project.bindings[0]?.skill).padStart(2,'0'):project.actionType;
 return looks[+$('look').value]+'-'+suffix
}
function actionControls(){
 const scoped=!!project.actionType,guard=scoped&&project.actionType!=='skill';
 $('actionType').value=project.actionType||'';
 $('who').parentElement.style.display=scoped?'none':'';
 $('what').parentElement.style.display=guard?'none':'';
 $('share').style.display=scoped?'none':'';
 $('embedLook').parentElement.style.display=scoped?'none':'';
 $('fx').disabled=guard;
 $('destination').textContent=scoped?'源码放入 src/ui/res/static/sprites 后重新构建。测试放入 data/resources/static/sprites 后重启。':'放到游戏 data/battle_effects 后重启。';
 $('direct').textContent=scoped?'另存动作':'保存到游戏目录';
 $('finish').textContent=window.showSaveFilePicker?$('direct').textContent:'下载特效包';
}
$('actionType').onchange=()=>{
 project.actionType=$('actionType').value;
 if(['defend','protect'].includes(project.actionType)){$('fx').value='off';project.poseOnly=true}
 actionControls();changed();gallery()
};
for(const [i,name] of actorNames.entries())$('look').add(new Option(name,i));
$('who').innerHTML=$('actor').innerHTML;
for(const [id,[name]] of Object.entries(skills))$('what').add(new Option(name+' · '+id,id));
$('who').value=0;$('what').value=7;
$('save').textContent='下载 .mmfx';
$('new').textContent='新建动作';
const mode=document.createElement('button');mode.id='switch';mode.textContent='高级编辑';$('new').before(mode);
const hero=(c,id,x,y,size)=>{
 if(id<0){const tile=personal[-1-id];if(tile){c.imageSmoothingEnabled=false;c.drawImage(tile,x-size/2,y-size*54/64,size,size)}return}
 const img=art().image;
 if(id==null||!img?.naturalWidth)return;
 c.imageSmoothingEnabled=false;
 c.drawImage(img,id%16*64,Math.floor(id/16)*64,64,64,x-size/2,y-size*54/64,size,size)
};
function picture(k){return k.motion===-1?-1-k.frame:art().clips[k.motion]?.[k.frame]}
function previewIds(){
 const clips=art().clips,keys=project.sequence;
 if(keys?.length&&keys.every(k=>picture(k)!=null))return keys.map(picture);
 return clips[project.pose??originalPose()]||clips[originalPose()]||clips[6]
}
function drawActor(){
 const ids=previewIds();if(!ids)return;
 ctx.save();ctx.globalCompositeOperation='destination-over';
 hero(ctx,ids[Math.floor(frame*ids.length/project.count)],project.poseOnly?128:88,143,128);
 ctx.fillStyle='#0b101aaa';ctx.beginPath();ctx.ellipse(project.poseOnly?128:88,143,30,5,0,0,7);ctx.fill();ctx.restore()
}
function tile(parent,id,fn,label='',active=false){
 const b=button(parent,'',fn,active),can=document.createElement('canvas');can.width=can.height=64;
 hero(can.getContext('2d'),id,32,60,64);b.append(can,label);return b
}
function recap(){
 if(project.actionType){
  $('recap').textContent=actionName()+'.mmfx';
  $('lookHelp').textContent='按当前外观命名。导入的自绘帧会保持原样。';
  return
 }
 const own=project.sequence?.length&&project.sequence.every(k=>k.motion===-1);
 $('embedLook').disabled=!!own;
 $('embedLook').checked=!own&&(project.embedLook??true);
 $('lookHelp').textContent=own?'已使用你导入的姿势，所有指定角色都播放这套图片。':$('embedLook').checked?'保存时写入'+$('look').selectedOptions[0].text+'的姿势图片，出招结束恢复本人。':'只引用本人动作号，缺少动作时游戏会用替代动作。';
 const b=project.bindings[0];
 const targets=project.bindings.filter(r=>r.skill===b?.skill&&r.motion===b?.motion);
 const subject=b?targets.map(r=>$('actor').options[r.actor+1].text).join('、')+' · '+skills[b.skill][0]:'还没有绑定';
 const pending=project.sequence?.some(k=>picture(k)==null)||project.pose!=null&&!art().clips[project.pose];
 $('recap').textContent=subject+' → '+(pending?'该外观缺少所选动作':project.sequence?.length?'自编动作 · '+project.sequence.length+' 张':project.pose==null?'原动作':'动作 '+project.pose)+(project.bindings.length>targets.length?' 等 '+project.bindings.length+' 条绑定':'');
}
$('embedLook').onchange=()=>{project.embedLook=$('embedLook').checked;changed()};
async function prepareMotionPack(pack){
 delete pack.motionFrames;
 // Expand the skill table's alternate motion IDs for every target, including the wildcard.
 for(const b of [...pack.bindings]){
  const [,primary,variants]=skills[b.skill];
  if(b.motion!==primary)continue;
  for(const motion of variants){
   if(!pack.bindings.some(r=>r.actor===b.actor&&r.skill===b.skill&&[motion,-1].includes(r.motion)))
    pack.bindings.push({...b,motion,linked:true});
  }
 }
 if(pack.bindings.length>128)throw Error('绑定超过 128 条');
 if(!pack.actionType&&!$('embedLook').checked)return;
 const clips=art().clips;
 let keys=pack.sequence;
 if(!keys?.length){
  if(pack.pose==null)return;
  if(!clips[pack.pose])throw Error('当前外观缺少动作，请重新点选动作卡');
  keys=clips[pack.pose].map((_,frame)=>({motion:pack.pose,frame}));
 }
 if(keys.every(k=>k.motion===-1))return;
 await art().image.decode();
 const cell=makeCell(),g=cell.getContext('2d',{willReadFrequently:true});
 const tiles=[],index=new Map();
 const bake=k=>{
  const id=picture(k);
  if(id==null)throw Error('当前外观缺少所选姿势，请重新选帧');
  if(!index.has(id)){
   index.set(id,tiles.length);
   if(id<0)tiles.push(pack.spritePixels[k.frame]);
   else{
    g.clearRect(0,0,64,64);
    g.drawImage(art().image,id%16*64,Math.floor(id/16)*64,64,64,0,0,64,64);
    tiles.push(base64(g.getImageData(0,0,64,64).data));
   }
  }
  return {motion:-1,frame:index.get(id)}
 };
 if(!pack.sequence?.length)pack.sourcePose=pack.pose;
 pack.sequence=keys.map(bake);
 for(const b of pack.bindings){
  if(!b.linked||skills[b.skill][1]!==pack.sourcePose||!clips[b.motion])continue;
  pack.motionFrames??={};
  pack.motionFrames[b.motion]=clips[b.motion].map((_,frame)=>bake({motion:b.motion,frame}).frame);
 }
 if(tiles.length>128)throw Error('动作分支图片超过 128 张');
 pack.spritePixels=tiles;pack.pose=null;pack.embedLook=false;
}
function showKeys(){
 $('choices').replaceChildren();$('keys').replaceChildren();$('mine').replaceChildren();
 const seq=project.sequence||[];
 function append(motion,i){
  if(seq.length>=32)return say('最多 32 张姿势');
  seq.push({motion,frame:i});project.sequence=seq;project.pose=null;$('pose').value='';
  changed();showKeys()
 }
 personal.forEach((_,i)=>tile('mine',-1-i,()=>append(-1,i)));
 (art().clips[source]||[]).forEach((id,i)=>tile('choices',id,()=>append(source,i)));
 seq.forEach((k,i)=>{
  const b=tile('keys',picture(k),()=>{seq.splice(i,1);changed();showKeys()});
  b.draggable=true;b.title='第 '+(i+1)+' 帧 · 拖动排序，点击移除';
  b.ondragstart=e=>e.dataTransfer.setData('application/mmfx-key',String(i));
  b.ondragover=e=>{e.preventDefault();b.classList.add('dragover')};
  b.ondragleave=()=>b.classList.remove('dragover');
  b.ondrop=e=>{
   e.preventDefault();b.classList.remove('dragover');
   const raw=e.dataTransfer.getData('application/mmfx-key');
   if(!/^\d+$/.test(raw)||+raw>=seq.length)return;
   seq.splice(i,0,seq.splice(+raw,1)[0]);changed();showKeys()
  }
 });
 recap()
}
function changed(){dirty=true;frame=0;paint();play(true);recap();say('已自动绑定 · 保存后重启生效')}
function gallery(){
 const pos=$('gallery').scrollTop;$('gallery').replaceChildren();
 const clips=art().clips;
 const labels={1:'挥击',6:'待机',33:'霸气爷们拳',34:'走光腿',36:'大吼',52:'格斗架势',53:'肘击',54:'台风削',56:'火炎歌舞伎',57:'套索踢',58:'研磨机'};
 const available=[...new Set([1,33,34,11,20,22,5,6,...Object.keys(clips).map(Number)])].filter(id=>clips[id]);
 for(const id of [null,...available]){
  const pictures=clips[id??originalPose()]||clips[6];
  if(!pictures)continue;
  const card=tile('gallery',pictures[Math.floor(pictures.length/2)],()=>{
   source=id??(clips[originalPose()]?originalPose():6);
   if(!$('compose').open||!project.sequence?.length){
    project.pose=id;$('pose').value=id??'';project.sequence=[];
   }
   changed();gallery()
  },id==null?'沿用原动作':labels[id]||'动作 '+id,$('compose').open?source===id:(project.pose??null)===id&&!project.sequence?.length);
  card.title='共 '+pictures.length+' 帧';
 }
 $('gallery').scrollTop=pos;showKeys()
}
function roleButtons(){
 const primary=+$('who').value,other=project.bindings.filter(b=>b.shared);
 $('alsoRoles').replaceChildren();$('share').hidden=primary===-1;
 $('share').querySelector('summary').textContent=other.length?'同时给其他角色使用 · 已选 '+other.length+' 人':'同时给其他角色使用';
 if(primary===-1)return;
 for(let i=0;i<=8;i++){
  if(i===primary)continue;
  const checked=other.some(b=>b.actor===i);
  const btn=button('alsoRoles',$('who').options[i+1].text,()=>{
   if(checked)project.bindings=project.bindings.filter(b=>!b.shared||b.actor!==i);
   else project.bindings.push({actor:i,shared:true});
   bindEasy();changed()
  },checked);
  btn.setAttribute('aria-pressed',String(checked))
 }
}
function bindEasy(){
 const skill=+$('what').value,actor=+$('who').value;
 const shared=actor<0?[]:project.bindings.filter(b=>b.shared&&b.actor!==actor).map(b=>b.actor);
 const extra=project.bindings.slice(1).filter(b=>!b.linked&&!b.shared);
 $('actor').value=actor;$('skill').value=skill;$('motion').value=originalPose();
 project.bindings=[{actor,skill,motion:originalPose()},...shared.map(id=>({actor:id,skill,motion:originalPose(),shared:true})),...extra];
 rules();roleButtons();
 if(!project.renamed){project.name=$('who').selectedOptions[0].text+(shared.length?'+'+shared.join('+'):'')+'-'+skills[skill][0]+'-'+skill;$('name').value=project.name}
}
function syncEasy(){
 actionControls();
 const b=project.bindings[0];
 $('who').value=b?.actor??0;$('what').value=b?.skill??7;
 $('look').value=actors[project.look]?project.look:0;
 if(!b)bindEasy();
 $('fx').value=project.poseOnly?'off':'own';
 $('compose').open=!!project.sequence?.length;
 source=project.pose??(art().clips[originalPose()]?originalPose():6);
 roleButtons();gallery();paint()
}
$('resetKeys').onclick=()=>{project.sequence=[];project.pose=null;$('pose').value='';changed();gallery()};
$('compose').ontoggle=gallery;
$('who').onchange=$('what').onchange=()=>{bindEasy();changed();gallery()};
$('look').onchange=()=>{project.look=+$('look').value;delete project.embedLook;source=6;changed();gallery()};
$('name').addEventListener('input',()=>project.renamed=true);
$('fx').onchange=()=>{
 const key=$('fx').value;project.poseOnly=key==='off';
 if(!['own','off'].includes(key)){
  if(!project.previousLayers)project.previousLayers=project.layers;
  const [color,kind]=key==='fire'?['#ff9048','slash']:key==='ice'?['#61daff','slash']:['#c391ff','bolt'];
  project.layers=['ring','spark',kind].map((k,i)=>({...layer(k,color),x:149,y:98,stop:project.count-1,size:[24,32,145][i],end:[155,185,185][i],angle:k==='slash'?-35:0,spin:k==='slash'?54:0}));
 }else if(key==='own'&&project.previousLayers){project.layers=project.previousLayers;delete project.previousLayers}
 selected=project.layers.length-1;changed();props();strip()
};
const makeNew=$('new').onclick;
$('new').onclick=()=>{
 if(!simple())return makeNew();
 if(!discard())return;
 fresh(false);project.poseOnly=true;project.pose=1;$('pose').value=1;syncEasy();changed()
};
mode.onclick=()=>{
 document.body.classList.toggle('simple');mode.textContent=simple()?'高级编辑':'返回简易版';
 $('hint').textContent=simple()?'人物动作示意 · 游戏沿用原特技节奏':'拖动画面定位特效';
 if(simple())syncEasy();else{$('noFx').checked=!!project.poseOnly;paint()}
};
$('noFx').onchange=()=>{project.poseOnly=$('noFx').checked;dirty=true;paint()};
$('finish').textContent=window.showSaveFilePicker?'保存到游戏目录':'下载特效包';
$('finish').onclick=()=>$(window.showSaveFilePicker?'direct':'save').click();
for(const a of actors){
 a.image=new Image();a.image.onload=()=>{if(a===art()){gallery();paint()}};a.image.src=a.sheet
}

let personal=[],sheets=[],cuts=[];
function makeCell(size=64){
 const c=document.createElement('canvas');c.width=c.height=size;return c
}
function restoreSprites(p){
 const data=p.spritePixels??[];
 if(!Array.isArray(data)||data.length>32)throw Error('自定义精灵数量无效');
 personal=data.map(s=>{
  const size=[64,128,256].find(n=>Math.ceil(n*n*4/3)*4===s?.length);
  if(typeof s!=='string'||!size)throw Error('精灵数据长度无效');
  const bytes=Uint8ClampedArray.from(atob(s),ch=>ch.charCodeAt(0));
  const c=makeCell(size);c.getContext('2d').putImageData(new ImageData(bytes,size,size),0,0);return c
 })
}
function sliceSheet(){
 const nx=+$('cols').value,ny=+$('rows').value,height=+$('bodySize').value;
 const status=$('sheetStatus');cuts=[];$('slices').replaceChildren();
 $('applySheet').disabled=$('manualSheet').disabled=true;
 if(![nx,ny,height].every(Number.isInteger)||nx<1||ny<1||height<8||height>64){status.textContent='请检查行列和高度（8–64）';return}
 const trim=$('alignSprite').value==='body',sizes=new Set();
 if(nx*ny*sheets.length>32){status.textContent='最多一次切出 32 格，请减少行列数';return}
 for(const img of sheets){
  const w=img.width/nx,h=img.height/ny;
  if(!Number.isInteger(w)||!Number.isInteger(h)){cuts=[];status.textContent='图片无法均分，请调整行列数';return}
  for(let y=0;y<ny;y++)for(let x=0;x<nx;x++){
   let sx=x*w,sy=y*h,sw=w,sh=h;
   if(trim){
    const crop=document.createElement('canvas');crop.width=w;crop.height=h;
    const context=crop.getContext('2d',{willReadFrequently:true});
    context.drawImage(img,-sx,-sy);
    const rgba=context.getImageData(0,0,w,h).data;
    let left=w,top=h,right=-1,bottom=-1;
    for(let j=0;j<h;j++)for(let i=0;i<w;i++)if(rgba[(j*w+i)*4+3]){
     left=Math.min(left,i);top=Math.min(top,j);right=Math.max(right,i);bottom=Math.max(bottom,j)
    }
    if(right<0)continue;
    sx+=left;sy+=top;sw=right-left+1;sh=bottom-top+1;
   }
   const scale=Math.min(64/sw,height/sh);
   const density=+$('spriteQuality').value||(scale>=1?1:scale>=0.5?2:4);
   const size=density*64,tw=Math.max(1,Math.round(sw*scale*density)),th=Math.max(1,Math.round(sh*scale*density));
   const c=makeCell(size),g=c.getContext('2d',{willReadFrequently:true});g.imageSmoothingEnabled=false;
   g.drawImage(img,sx,sy,sw,sh,Math.floor((size-tw)/2),Math.max(0,54*density-th),tw,th);
   const pixels=g.getImageData(0,0,size,size).data;
   if(!pixels.some((v,i)=>i%4===3&&v))continue;
   sizes.add(size);cuts.push(base64(pixels));$('slices').append(c)
  }
 }
 if(!cuts.length){status.textContent='没有可见的姿势';return}
 status.textContent='已切出 '+cuts.length+' 张姿势，自动跳过透明空格。'+
  ' 保存画格 '+[...sizes].join(' / ')+' 像素。'+(sheets.length===1?' 每格原图 '+sheets[0].width/nx+' × '+sheets[0].height/ny+'。':'');
 $('applySheet').disabled=false;$('manualSheet').disabled=personal.length+cuts.length>32;
 if($('manualSheet').disabled)status.textContent+=' 素材已满，可按顺序替换。'
}
async function loadSheets(files){
 if(!files.length||files.some(f=>!f.name.toLowerCase().endsWith('.png'))||files.length>32||files.reduce((a,f)=>a+f.size,0)>20*1024*1024)throw Error('请选择 1–32 张 PNG，合计不超过 20 MB');
 files.sort((a,b)=>a.name.localeCompare(b.name,'zh',{numeric:true}));
 const loaded=[];let count=0;
 for(const file of files){
  const url=URL.createObjectURL(file),img=new Image();
  try{img.src=url;await img.decode()}finally{URL.revokeObjectURL(url)}
  count+=img.width*img.height;
  if(count>16777216)throw Error('精灵总像素过多，请缩小图片');
  loaded.push(img)
 }
 sheets=loaded;
 const a=sheets[0];
 const mixed=loaded.some(img=>img.width!==a.width||img.height!==a.height);
 const tagged=files[0].name.match(/_格(64|128|256)(?: \(\d+\))?\.png$/i);
 const cell=tagged?+tagged[1]:[64,128,256].find(n=>a.width%n===0&&a.height%n===0&&a.width*a.height<=32*n*n)||64;
 const grid=files.length===1&&(tagged||a.width!==a.height||![64,128,256].includes(a.width))&&
  a.width%cell===0&&a.height%cell===0&&a.width*a.height<=32*cell*cell;
 $('cols').value=grid?a.width/cell:1;
 $('rows').value=grid?a.height/cell:1;
 const square=loaded.every(img=>img.width===img.height);
 $('alignSprite').value=mixed&&!square?'body':'cell';
 $('spriteQuality').value=0;
 $('bodySize').value=grid||square?64:30;
 $('sheetLabel').textContent=files.length===1?files[0].name+' · '+a.width+' × '+a.height:files.length+' 张 PNG · 按文件名排序';
 sliceSheet();$('sheetDialog').showModal()
}
choose('drop','spriteFiles',loadSheets);
for(const k of ['cols','rows','bodySize','alignSprite','spriteQuality'])$(k).oninput=sliceSheet;
document.addEventListener('dragover',e=>{if(e.dataTransfer.types.includes('Files'))e.preventDefault()});
document.addEventListener('drop',async e=>{
 if(!e.dataTransfer.files.length)return;e.preventDefault();
 try{if(!simple())mode.click();await loadSheets([...e.dataTransfer.files])}catch(err){say(err.message)}
});
$('cancelSheet').onclick=()=>$('sheetDialog').close();
$('sheetDialog').onclose=()=>{sheets=[];cuts=[];$('slices').replaceChildren()};
function applyCut(auto){
 if(!cuts.length)return;
 if(auto&&(personal.length||project.sequence?.length)&&!confirm('替换当前自编动作和导入素材？原文件不会被修改。'))return;
 project.spritePixels=auto?cuts:[...(project.spritePixels||[]),...cuts];
 restoreSprites(project);
 if(auto){
  project.sequence=cuts.map((_,frame)=>({motion:-1,frame}));project.pose=null;$('pose').value='';
  project.count=Math.max(project.count,cuts.length);$('count').value=project.count;$('timeline').max=project.count-1
 }
 $('sheetDialog').close();$('compose').open=true;changed();gallery();strip()
}
$('manualSheet').onclick=()=>applyCut(false);$('applySheet').onclick=()=>applyCut(true);
