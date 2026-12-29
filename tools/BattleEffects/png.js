// PNG export uses the highest selected cell density, never the zoomed preview or its shadow.
const pngButton=document.createElement('button');
pngButton.id='png';pngButton.textContent='导出 PNG';$('open').after(pngButton);
const pngDialog=document.createElement('dialog');
pngDialog.innerHTML=`
<h3>导出透明 PNG</h3>
<label>内容<select id="pngKind"><option value="motion">人物动作 · 按出招顺序</option><option value="custom">导入的姿势 · 按素材顺序</option><option value="effects">特效图层 · 不含人物</option></select></label>
<label>格式<select id="pngMode"><option value="sheet">整张精灵表</option><option value="one">单张图片</option></select></label>
<label id="pngPick">第几帧<input id="pngFrame" type="number" min="1" value="1"></label>
<div style="text-align:center;background:#353c48;border-radius:6px;padding:10px"><canvas id="pngPreview" style="margin:auto;cursor:default;max-height:300px;object-fit:contain"></canvas></div>
<p id="pngInfo" class="muted"></p>
<div class="row"><button id="pngCancel">取消</button><i></i><button class="primary" id="pngGet">下载 PNG</button></div>`;
document.body.append(pngDialog);
const pngCanvas=$('pngPreview');
function pngFrames(){
 const kind=$('pngKind').value;
 if(kind==='custom')return personal.map((_,i)=>-1-i);
 if(kind==='effects')return Array.from({length:project.count},(_,i)=>i);
 const keys=project.sequence;
 if(keys?.length)return keys.map(picture);
 const motion=project.pose??project.bindings[0]?.motion;
 return art().clips[motion===-1||motion==null?originalPose():motion]||[]
}
function renderPng(reset=false){
 const ids=pngFrames(),fx=$('pngKind').value==='effects',single=$('pngMode').value==='one';

 $('pngPick').hidden=!single;$('pngPick').style.display=single?'flex':'none';
 $('pngFrame').max=ids.length;
 if(reset)$('pngFrame').value=1+Math.floor(frame*ids.length/project.count);
 const number=clamp(Math.floor(+$('pngFrame').value)||1,1,ids.length);
 const selectedIds=single?ids.slice(number-1,number):ids;
 const w=fx?256:Math.max(64,...selectedIds.map(id=>id<0?personal[-1-id]?.width||64:64)),h=fx?192:w;
 let cols=Math.max(1,Math.ceil(Math.sqrt(selectedIds.length)));
 for(let n=cols;n<=Math.min(12,cols+2);n++)if(selectedIds.length%n===0){cols=n;break}
 const rows=Math.max(1,Math.ceil(selectedIds.length/cols));
 pngDialog.dataset.cell=w;pngCanvas.width=w*cols;pngCanvas.height=h*rows;
 const valid=ids.length>0&&!ids.some(id=>id==null);
 $('pngGet').disabled=!valid;
 if(!valid){$('pngInfo').textContent='当前外观缺少该动作，请更换预览外观或选择其他动作。';return}
 const out=pngCanvas.getContext('2d'),cell=document.createElement('canvas');cell.width=w;cell.height=h;
 const g=cell.getContext('2d');out.imageSmoothingEnabled=false;
 selectedIds.forEach((id,i)=>{
  const x=(i%cols)*w,y=Math.floor(i/cols)*h;
  if(fx){draw(g,id);out.drawImage(cell,x,y)}
  else if(id<0)out.drawImage(personal[-1-id],x,y,w,h);
  else out.drawImage(art().image,id%16*64,Math.floor(id/16)*64,64,64,x,y,w,h)
 });
 $('pngInfo').textContent=(single?'第 '+number+' / '+ids.length+' 帧':ids.length+' 帧 · '+cols+' 列 × '+rows+' 行')+' · 每格 '+w+' × '+h+' px'+(fx?'':' · 已按游戏素材尺寸输出，不含预览背景')
}
pngButton.onclick=async()=>{
 play(false);
 try{await art().image.decode()}catch{say('人物素材未加载，请重新打开编辑器');return}
 $('pngKind').options[1].disabled=!personal.length;
 $('pngKind').value=project.poseOnly||project.pose!=null||project.sequence?.length?'motion':'effects';
 $('pngMode').value='sheet';renderPng(true);pngDialog.showModal()
};
$('pngMode').onchange=$('pngKind').onchange=()=>renderPng(true);
$('pngFrame').oninput=()=>renderPng();
$('pngCancel').onclick=()=>pngDialog.close();
$('pngGet').onclick=()=>{
 const label={motion:'动作',custom:'素材',effects:'特效'}[$('pngKind').value];
 const single=$('pngMode').value==='one';
 const suffix=single?'_帧'+String(clamp(Math.floor(+$('pngFrame').value)||1,1,pngFrames().length)).padStart(3,'0'):'_精灵表';
 const a=document.createElement('a');
 a.download=project.name.replace(/[\\/:*?"<>|]/g,'_')+'_'+label+suffix+(label==='特效'?'':'_格'+(single?pngCanvas.width:pngDialog.dataset.cell))+'.png';
 a.href=pngCanvas.toDataURL('image/png');a.click();say('已导出 '+a.download)
};
