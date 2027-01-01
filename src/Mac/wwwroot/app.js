"use strict";
const $ = id => document.getElementById(id);
const audio = $("audio"), grid = $("grid"), menu = $("menu");
const fields = [
  ["title","Title",230],["artistDisplay","Track artist",155],["artist","Artist",150],
  ["album","Album",160],["genre","Genre",100],["disc","Disc",48],["number","#",52],
  ["year","Year",58],["addedAt","Date added",110],["length","Time",65],["filePath","File path",300],["format","Format",78],["bitrate","kbps",62]
];
let columns = new Set(["title","artist","album","length","addedAt"]), source=[], visible=[], lists=[], queue=[];
const addedDateFormat=new Intl.DateTimeFormat();
let selection=new Set(), anchor=-1, cursor=-1, section="Songs", listId="", sort="artist", direction=1, playing=null, queueAt=-1;
let connected=false, songCount=0, songRequest=0, scrollTimer, reconnecting, opening;
let remote=null,castBusy=false,previewVolume=false;
let setupBusy=false;
function setSetupBusy(busy){
  setupBusy=busy;
  $("setupBusy").hidden=!busy;
  document.body.setAttribute("aria-busy",String(busy));
  for(const child of document.body.children)if(!["setupBusy","review","settings"].includes(child.id))child.inert=busy;
}
const trackDragType="application/x-mixamp-tracks";
let trackDrag;
let rowHeight=24,headerHeight=28;
let collectionTotal=null, exactCount=true;
const songPageSize=128, songPages=new Map(), pendingSongs=new Map();
let missingSongs=new Set(), connectionMessage="", retryOffset;
const songErrors=new Map();
let songSort="artist", songDirection=1, sortSaved=Promise.resolve();
let glassWanted=false, meterStyle="Pixel spectrum", visualizerStyles=[];
let clicktunesAccents=[], clicktunesAccent;
let themes=[], currentTheme="", spectrumInk="#16696B";
let eqMode="Auto", ctx, filters, preamp, analyser, fft, waveform, frame=0, lastFrame=0, sequence=0, eqSeq=0, clipEnd=null;
const collator=new Intl.Collator(undefined,{numeric:true,sensitivity:"base"});
const time=s=>Math.floor(Math.max(0,s||0)/60)+":"+String(Math.floor(Math.max(0,s||0))%60).padStart(2,"0");
async function call(action, params={}, signal) {
  if(reconnecting && !connected && !action.startsWith("nav") && !action.startsWith("local") && !["resume","config","launchSongs","setting","saveLibrarySearch","connectionInfo","downloadedIds","downloads","warmQueue","clearQueueAudio","inspectorInfo","favorite","lyrics"].includes(action))await reconnecting;
  const res=await fetch("/command",{method:"POST",headers:{"Content-Type":"application/json","X-Mixamp":"app"},signal,body:JSON.stringify({action,...params})});
  const data=await res.json();
  if(!res.ok){const error=Error(data.error||"Request failed");error.offline=data.offline===true;throw error;}
  return data;
}
function run(fn){return async (...args)=>{try{await fn(...args);}catch(e){if(e.message!=="Canceled" && e.name!=="AbortError")$("status").textContent=e.message;}};}
let popupTrigger=null;
function closePopup(restore=false){
  menu.hidden=true;
  popupTrigger?.setAttribute("aria-expanded","false");
  if(restore)popupTrigger?.focus({preventScroll:true});
  popupTrigger=null;
}
function popup(entries,x,y,trigger=null){
  closePopup();popupTrigger=trigger;
  menu.classList.toggle("castMenu",trigger===$("cast"));
  trigger?.setAttribute("aria-expanded","true");
  menu.replaceChildren();
  for(const [label,fn,style] of entries){
    const b=document.createElement(style==="provider"?"div":"button");
    b.textContent=label;
    if(style)b.className=style;
    if(style!=="provider"){b.disabled=!fn;b.onclick=run(async()=>{closePopup(true);await fn();});}
    menu.append(b);
  }
  menu.hidden=false;menu.style.left=Math.max(2,Math.min(x,innerWidth-menu.offsetWidth-4))+"px";
  menu.style.top=Math.max(titleBarHeight+2,Math.min(y,innerHeight-menu.offsetHeight-4))+"px";menu.querySelector("button:enabled")?.focus({preventScroll:true});
}
document.addEventListener("pointerdown",e=>{if(!menu.hidden&&!menu.contains(e.target))closePopup();});
document.addEventListener("keydown",e=>{if(e.key==="Escape"&&!menu.hidden){e.preventDefault();closePopup(true);}});
const toolEntries=new Map();
function tool(id,entries){toolEntries.set(id,entries);$(id).onclick=e=>{const r=e.currentTarget.getBoundingClientRect();popup(entries(),r.left,r.bottom+2);};}
function applyTheme(entry) {
  if(!entry)return;
  currentTheme=entry.name;
  const root=document.documentElement;
  root.dataset.theme=entry.name;
  for(const [key,value] of Object.entries(entry.palette))root.style.setProperty("--"+key,value);
  const [r,g,b]=entry.palette.paper.slice(1).match(/../g).map(hex=>parseInt(hex,16));
  root.style.colorScheme=(.2126*r+.7152*g+.0722*b)>145?"light":"dark";
  layoutLimeShell();
  $("inspect").hidden=traditionalLime();
  if($("inspect").hidden && !$("inspector").hidden)setDetailsOpen(false);
  syncGlass();
  const classic=entry.name==="Bitstream 98", seek=$("seek");
  const seekParent=document.querySelector(traditionalLime()?"#limeSeek":classic?"header":".deck");
  if(seek.parentElement!==seekParent)seekParent.append(seek);
  // Only the LCD uses the light palette in Clicktunes Dark.
  const lcd=entry.name==="Clicktunes Dark" ? themes.find(t=>t.name==="Clicktunes")?.palette : null;
  const deck=document.querySelector(".deck");
  for(const key of ["ink","muted","accent","paper"])deck.style.setProperty("--"+key,lcd?.[key]??"");
  spectrumInk=lcd?.accent ?? entry.palette.accent;
}
// Keep the original controls (and their playback state) when docking them in the skin.
const limeSlots=[[".transport","limeKeys"],["#cast","limeCast"],[".volume","limeVolume"],["#bars","limeScreen"]]
  .map(([selector,slot])=>{
    const node=document.querySelector(selector), home=document.createComment(selector);
    node.before(home);return {node,home,slot:$(slot)};
  });
const limeStop=document.createElement("button");
limeStop.title="Stop";limeStop.setAttribute("aria-label","Stop");
limeStop.onclick=run(async()=>{
  if(castBusy)return;
  if(castDevice){await castControl("stop");return;}
  audio.pause();if(playing)audio.currentTime=0;
  clearQueueAudio();
});
function updateLimeCaption(){
  if(currentTheme!=="LimeWireframe")return;
  $("limeCaption").firstElementChild.textContent=$("now").textContent;
  $("limeCaption").lastElementChild.textContent=$("clock").textContent;
}
const captionObserver=new MutationObserver(updateLimeCaption);
for(const id of ["now","clock"])captionObserver.observe($(id),{childList:true,characterData:true,subtree:true});
const meterLabel=$("limeMeter").querySelector("span");
const limeViews=["Visualizer","Tracks","EQ"];
let limeView=0, limeLibraryOpen=false, limeNavOpen=false, limeTrackPage=0, limeStyle="traditional";
const radioHome=document.createComment("radio");
$("radioPane").before(radioHome);
function traditionalLime(){return currentTheme==="LimeWireframe" && limeStyle==="traditional";}
$("limeWindowKeys").querySelectorAll("button").forEach((button,index)=>{
  button.onclick=()=>window.external?.sendMessage?.(index?"head-close":"head-minimize");
});
function displayLimeView(){
  const view=limeViews[limeView];
  $("limeShell").dataset.view=view;
  meterLabel.textContent=limeView===0?meterStyle:view;
  if(view==="Tracks")renderLimeTracks();
}
$("limeMeter").querySelectorAll("button").forEach((button,index)=>{
  button.onclick=()=>{
    limeView=(limeView+(index?1:-1)+limeViews.length)%limeViews.length;
    displayLimeView();
  };
});
const wingWidths={browseWidth:260,libraryWidth:264};
function updateWingSize(){
  sizeLimeShell();
  if(traditionalLime())window.external?.sendMessage?.("head-drawers:"+
    (limeNavOpen?wingWidths.browseWidth:0)+","+(limeLibraryOpen?wingWidths.libraryWidth:0));
}
function configureWingGrip(button,key,direction){
  let drag;
  function resize(value,scale){
    const other=key==="browseWidth"?(limeLibraryOpen?wingWidths.libraryWidth:0):(limeNavOpen?wingWidths.browseWidth:0);
    const max=Math.max(190,Math.min(4096,Math.floor(screen.availWidth/scale)-236-other));
    wingWidths[key]=Math.max(190,Math.min(max,Math.round(value)));
    updateWingSize();
  }
  const scale=()=>$("limeShell").getBoundingClientRect().width/236;
  const save=run(()=>call("setting",{id:key,value:String(wingWidths[key])}));
  button.onpointerdown=e=>{
    if(e.button!==0 || drag)return;
    drag={x:e.screenX,width:wingWidths[key],scale:scale(),id:e.pointerId};
    button.setPointerCapture(e.pointerId);
  };
  button.onpointermove=e=>{
    if(drag?.id===e.pointerId)resize(drag.width+direction*(e.screenX-drag.x)/drag.scale,drag.scale);
  };
  button.onlostpointercapture=()=>{if(drag){drag=null;save();}};
  button.onkeydown=e=>{
    if(!["ArrowLeft","ArrowRight"].includes(e.key))return;
    e.preventDefault();resize(wingWidths[key]+direction*(e.key==="ArrowLeft"?-16:16),scale());save();
  };
}
configureWingGrip($("resizeBrowse"),"browseWidth",-1);
configureWingGrip($("resizeLibrary"),"libraryWidth",1);
function displayLimeDrawers(){
  const root=document.documentElement;
  root.classList.toggle("limeNavOpen",limeNavOpen);
  root.classList.toggle("limeShelfOpen",limeLibraryOpen);
  $("limeNav").setAttribute("aria-expanded",String(limeNavOpen));
  $("limeShelf").setAttribute("aria-expanded",String(limeLibraryOpen));
  const radio=$("radioPane");
  if(limeNavOpen && radio.parentElement!==$("sourcesRail"))$("sourcesRail").append(radio);
  if(!limeNavOpen && radio.parentElement!==radioHome.parentElement)radioHome.after(radio);
  updateWingSize();
}
$("limeNav").onclick=()=>{limeNavOpen=!limeNavOpen;displayLimeDrawers();};
$("limeShelf").onclick=()=>{limeLibraryOpen=!limeLibraryOpen;displayLimeDrawers();};
$("sourcesRail").addEventListener("click",e=>{
  if(traditionalLime() && e.target.closest("#songs,#queue,#localLibrary,#localLinks button,#navLibrary,#navRadio,#navLinks button,#createLocal,#lists button,#radioPane .station")){
    limeLibraryOpen=true;displayLimeDrawers();
  }
});
$("closeBrowseWing").onclick=()=>$("limeNav").click();
$("closeLibraryWing").onclick=()=>$("limeShelf").click();
async function chooseLimeStyle(style){
  await call("setting",{id:"limeStyle",value:style});
  limeStyle=style;applyTheme(themes.find(t=>t.name===currentTheme));
}
$("limeLibrary").onclick=run(()=>chooseLimeStyle("modern"));
$("limeTraditional").onclick=run(()=>chooseLimeStyle("traditional"));
document.querySelector("header").addEventListener("mousedown",e=>{
  if(e.button!==0 || e.defaultPrevented)return;
  // The traditional header also spans transparent space outside the clipped skin.
  if(!e.target.closest(".headOnly #limeShell,.headOnly .wingArt,.limeModern header"))return;
  if(e.target.closest("button,a,input,label,select,textarea,[draggable=true],#limeTracks,#albumPanel"))return;
  e.preventDefault();
  window.external?.sendMessage?.("head-drag");
});
function sizeLimeShell(){
  if(!traditionalLime())return;
  // All chrome uses the same pixel coordinates as the 820 × 462 skin atlas.
  const width=236+(limeNavOpen?wingWidths.browseWidth:0)+(limeLibraryOpen?wingWidths.libraryWidth:0);
  document.documentElement.style.setProperty("--browse-pixels",wingWidths.browseWidth);
  document.documentElement.style.setProperty("--library-pixels",wingWidths.libraryWidth);
  const scale=Math.min(innerWidth/width,innerHeight/404,283/236);
  document.documentElement.style.setProperty("--skin-pixel",scale+"px");
  $("limeShell").style.zoom=scale;
}
window.addEventListener("resize",sizeLimeShell);
function layoutLimeShell(){
  const active=traditionalLime();
  document.documentElement.classList.toggle("headOnly",active);
  document.documentElement.classList.toggle("limeModern",currentTheme==="LimeWireframe" && !active);
  $("limeTraditional").hidden=currentTheme!=="LimeWireframe" || active;
  $("limeShell").hidden=!active;
  limeNavOpen=limeLibraryOpen=false;
  displayLimeDrawers();
  for(const {node,home,slot} of limeSlots){
    if(active)slot.append(node);else home.after(node);
  }
  if(active){
    $("next").before(limeStop);displayLimeView();
    sizeLimeShell();updateLimeCaption();renderLimeTracks();run(setTone)();
  }else limeStop.remove();
}
function renderLimeTracks(){
  if(!traditionalLime())return;
  const panel=$("limeTracks");
  const start=limeLibraryOpen?Math.max(0,Math.floor(grid.scrollTop/rowHeight)):
    Math.min(limeTrackPage,Math.max(0,Math.floor((rowCount()-1)/8)*8));
  const rows=document.createDocumentFragment();
  for(let i=start;(!grid.hidden || artistOverview) && i<Math.min(start+Math.max(8,Math.ceil(grid.clientHeight/rowHeight)),rowCount());i++){
    const song=trackAt(i);
    if(!song)continue;
    const row=document.createElement("button"),name=document.createElement("span"),duration=document.createElement("small");
    row.dataset.index=i;row.title=song.title;name.textContent=song.title;duration.textContent=song.length;markDownloaded(name,song);
    row.draggable=connected && !isNav(song) && !isLocal(song) && !!song.id;
    row.classList.toggle("current",isCurrentRow(song));
    row.append(name,duration);rows.append(row);
  }
  if(!limeLibraryOpen && (!grid.hidden || artistOverview) && (start>0 || start+8<rowCount())){
    const nav=document.createElement("nav");
    for(const [step,title] of [[-8,"Previous tracks"],[8,"Next tracks"]]){
      const button=document.createElement("button");
      button.textContent=step<0?"◀":"▶";button.setAttribute("aria-label",title);
      button.disabled=step<0?start===0:start+8>=rowCount();
      button.onclick=run(async()=>{
        limeTrackPage=start+step;
        if(ranged() && !trackAt(limeTrackPage))await songPage(limeTrackPage-limeTrackPage%songPageSize);
        panel.scrollTop=0;renderLimeTracks();
      });
      nav.append(button);
    }
    rows.append(nav);
  }
  panel.replaceChildren(rows);
  if(!panel.children.length)panel.textContent=grid.hidden && !artistOverview?"Radio stations":rowCount()?"Loading tracks…":"No tracks in this view";
}
$("limeTracks").onclick=run(async e=>{
  const row=e.target.closest("button[data-index]");
  if(row){select(Number(row.dataset.index),{});await startSelection();}
});
$("limeTracks").onwheel=e=>{
  const panel=e.currentTarget;
  const atEdge=e.deltaY<0?panel.scrollTop===0:panel.scrollTop+panel.clientHeight>=panel.scrollHeight-1;
  if(atEdge){e.preventDefault();grid.scrollTop+=e.deltaY;}
};
const limeBandInputs=["Bass","Mid","Treble"].map(name=>{
  const label=document.createElement("label"),slider=document.createElement("input");
  slider.type="range";slider.min=-6;slider.max=6;slider.step=.5;slider.value=0;
  slider.setAttribute("aria-label",name+" gain");
  slider.onchange=run(async()=>{
    eqMode="Custom|"+limeBandInputs.map(b=>b.value).join("|");
    await call("setting",{id:"eq",value:eqMode});await setTone();
  });
  label.append(slider,name);$("limeBands").append(label);return slider;
});
$("limePreset").onclick=e=>{const r=e.currentTarget.getBoundingClientRect();popup(toolEntries.get("eq")(),r.left,r.bottom);};
let titleBarHeight=0;
const reducedGlass=matchMedia("(prefers-reduced-transparency: reduce), (forced-colors: active)");
const playbackGroups=[...document.querySelectorAll("header .transport,header .deck,header .volume")];
function layoutPlaybackGlass(){
  if(!document.documentElement.classList.contains("liquid"))return;
  const boxes=playbackGroups.map(group=>{
    const r=group.getBoundingClientRect();
    return [r.left,r.top,r.width,r.height,innerHeight-r.bottom,parseFloat(getComputedStyle(group).borderTopLeftRadius)];
  });
  window.external.sendMessage("playback-glass:"+JSON.stringify(boxes));
}
const playbackLayout=new ResizeObserver(layoutPlaybackGlass);
for(const group of playbackGroups)playbackLayout.observe(group);
window.addEventListener("resize",layoutPlaybackGlass);
function syncGlass(){
  const requested=currentTheme!=="LimeWireframe" && (glassWanted || currentTheme==="Bitstream 98");
  const on=requested&&!reducedGlass.matches;
  if(window.external?.sendMessage)window.external.sendMessage((document.documentElement.classList.contains("headOnly")?"head:":on?"glass:":requested?"muted:":"theme:")+currentTheme);
  else document.documentElement.classList.toggle("glass",on);
}
reducedGlass.addEventListener("change",()=>{if(currentTheme)syncGlass();});
function applyClicktunesAccent(accent){
  clicktunesAccent=accent;
  const style=document.documentElement.style;
  style.setProperty("--ct-accent-top",accent.top);
  style.setProperty("--ct-accent-bottom",accent.bottom);
  style.setProperty("--ct-accent-text",accent.text);
  style.setProperty("--ct-marker-light",accent.name==="Graphite"?"#23538a":accent.bottom);
  style.setProperty("--ct-marker-dark",accent.name==="Graphite"?"#89baf2":accent.top);
}
const fontChoices={system:"System",ubuntu:"Ubuntu",barlow:"Barlow",atkinson:"Atkinson Hyperlegible Next",theme:"Theme font"};
function applyFont(key){
  document.documentElement.dataset.font=Object.hasOwn(fontChoices,key)?key:"system";
}
function ask(title,{value,choices,lines,connection=false,secret=false,confirmLabel="Continue"}={}){
  const dlg=$("review"),body=$("reviewBody"); body.replaceChildren();dlg.querySelector("h2").textContent=title;
  let control,remote;
  if(choices && lines?.length){const note=document.createElement("p");note.textContent=lines.join("\n");body.append(note);}
  if(choices){if(!choices.length)throw Error("No entries available.");control=document.createElement("select");
    for(const c of choices)control.add(new Option(c.name,c.id));body.append(control);}
  else if(value!==undefined){control=document.createElement("input");control.type=secret?"password":"text";control.value=value;body.append(control);}
  else body.textContent=(lines||[]).join("\n\n");
  if(connection){
    const label=document.createElement("label");label.className="connectionRoute";
    control.setAttribute("aria-label",title);
    remote=document.createElement("input");remote.type="checkbox";
    label.append(remote,"Remote only");body.append(label);
    const update=()=>{const route=choices[control.selectedIndex].remote;label.hidden=route===undefined;remote.checked=route===true;};
    control.onchange=update;update();
  }
  $("confirm").textContent=confirmLabel;dlg.showModal();control?.focus();if(control?.select)control.select();
  return new Promise((resolve,reject)=>{
    const close=ok=>{dlg.oncancel=null;dlg.close();$("confirm").textContent="Continue";ok?resolve(connection?{id:control.value,remote:remote.checked}:control?control.value:true):reject(Error("Canceled"));if(secret)control.value="";};
    $("confirm").onclick=()=>close(true);$("cancel").onclick=()=>close(false);dlg.oncancel=e=>{e.preventDefault();close(false);};
    if(control)control.onkeydown=e=>{if(e.key==="Enter")close(true);};
  });
}
const columnWidths={},minColumnWidth=44,maxColumnWidth=4096;
let columnSave=Promise.resolve();
function layoutColumns(shown){
  grid.style.setProperty("--cols",shown.map(([key,,min])=>columnWidths[key]!==undefined?
    columnWidths[key]+"px":`minmax(${min}px,${key==="title"?2:1}fr)`).join(" "));
  grid.style.setProperty("--width",shown.reduce((sum,[key,,min])=>sum+(columnWidths[key]??min),0)+"px");
}
function saveColumnSetting(id,value){
  columnSave=columnSave.catch(()=>{}).then(()=>call("setting",{id,value}));
  return columnSave;
}
const columnHead=$("head");
let columnDrag,suppressColumnClick=false;
function columnTarget(dx){
  const {cell,x}=columnDrag;
  // A short tug swaps neighbors; further moves follow the pointer.
  const sibling=dx<0?"previousElementSibling":"nextElementSibling";
  let target=cell[sibling];
  if(!target)return cell;
  while(target[sibling]){
    const r=target[sibling].getBoundingClientRect();
    if(dx<0?x>r.right-12:x<r.left+12)break;
    target=target[sibling];
  }
  return target;
}
function previewColumnMove(){
  const drag=columnDrag, bounds=grid.getBoundingClientRect();
  const head=columnHead.getBoundingClientRect(), dx=drag.x-drag.start;
  let target=drag.cell;
  // Measure the return zone in screen coordinates, independent of edge scrolling.
  if(drag.y>=head.top && drag.y<head.bottom && Math.abs(dx)>=drag.threshold){
    const step=drag.x<bounds.left+24?-10:drag.x>bounds.right-24?10:0;
    const left=grid.scrollLeft;
    if(step)grid.scrollLeft+=step;
    target=columnTarget(dx+grid.scrollLeft-drag.scroll);
    if(target!==drag.cell){
      if(grid.scrollLeft!==left)drag.frame=requestAnimationFrame(previewColumnMove);
      // Widen only behind the pointer so a short outward tug stays a swap.
      drag.threshold=Math.max(drag.threshold,Math.min(25,Math.abs(dx)-3));
    }
  }
  const keep=target===drag.cell;
  if(keep)grid.scrollLeft=drag.scroll;
  if(target===drag.target)return;
  drag.target?.classList.remove("insertBefore","insertAfter");
  drag.target=target;
  drag.cell.classList.toggle("keepColumn",keep);
  if(keep){
    const x=Math.max(bounds.left+60,Math.min(bounds.right-60,drag.start));
    drag.cell.style.setProperty("--keepX",x-drag.cell.getBoundingClientRect().left+"px");
  }else target.classList.add(target.offsetLeft<drag.cell.offsetLeft?"insertBefore":"insertAfter");
}
function finishColumnMove(commit=false){
  if(!columnDrag)return;
  const {button,id,cell,target,frame,scroll}=columnDrag;
  columnDrag=null;
  cancelAnimationFrame(frame);
  if(!commit)grid.scrollLeft=scroll;
  cell.classList.remove("movingColumn","keepColumn");
  cell.style.removeProperty("--keepX");
  target?.classList.remove("insertBefore","insertAfter");
  suppressColumnClick=true;
  if(button.hasPointerCapture(id))button.releasePointerCapture(id);
}
columnHead.onpointerdown=e=>{
  if(e.button!==0 || !e.isPrimary || columnDrag)return;
  suppressColumnClick=false;
  const button=e.target.closest("button");
  if(!button)return;
  button.setPointerCapture(e.pointerId);
  columnDrag={button,cell:button.parentElement,id:e.pointerId,start:e.clientX,startY:e.clientY,scroll:grid.scrollLeft,threshold:10};
};
columnHead.onpointermove=e=>{
  const drag=columnDrag;
  if(drag?.id!==e.pointerId || (!drag.target && Math.max(Math.abs(e.clientX-drag.start),Math.abs(e.clientY-drag.startY))<4))return;
  drag.cell.classList.add("movingColumn");
  drag.x=e.clientX;drag.y=e.clientY;
  cancelAnimationFrame(drag.frame);
  previewColumnMove();
};
columnHead.onpointerup=run(async e=>{
  if(columnDrag?.id!==e.pointerId)return;
  const {cell,target}=columnDrag;
  if(!target){columnDrag=null;return;}
  const head=columnHead.getBoundingClientRect();
  if(cell===target || e.clientY<head.top || e.clientY>=head.bottom){finishColumnMove();return;}
  finishColumnMove(true);
  const index=heading=>fields.findIndex(([key])=>key===heading.firstElementChild.dataset.field);
  const from=index(cell),to=index(target);
  fields.splice(to,0,...fields.splice(from,1));
  headers();render();
  await saveColumnSetting("columnOrder",fields.map(([key])=>key).join("|"));
});
columnHead.onpointercancel=columnHead.onlostpointercapture=e=>{
  if(columnDrag?.id===e.pointerId)finishColumnMove();
};
document.addEventListener("keydown",e=>{
  if(e.key==="Escape" && columnDrag){e.preventDefault();finishColumnMove();}
});
columnHead.addEventListener("click",e=>{
  if(e.detail && suppressColumnClick){e.stopPropagation();e.preventDefault();}
},true);
// The right half of a divider's hit area depends on the next heading's width.
const columnGrips=new ResizeObserver(entries=>{
  for(const {target,contentRect} of entries){
    const previous=target.previousElementSibling;
    if(previous)previous.style.setProperty("--gripOverlap",Math.max(0,Math.min(24,contentRect.width/2-12))+"px");
  }
});
function configureColumnResize(cell,key,label,shown){
  const grip=document.createElement("span");
  grip.className="columnGrip";grip.tabIndex=0;grip.setAttribute("role","separator");
  grip.setAttribute("aria-orientation","vertical");grip.setAttribute("aria-label","Resize "+label);
  grip.title="Drag to resize "+label+"; use Left or Right when focused";
  grip.setAttribute("aria-valuemin",minColumnWidth);grip.setAttribute("aria-valuemax",maxColumnWidth);
  const width=()=>Math.round(grip.parentElement.getBoundingClientRect().width);
  function resize(value){
    // Keep the divider's left-hand neighbors stationary as flexible columns reflow.
    for(const cell of $("head").children){
      const field=cell.firstElementChild.dataset.field;
      if(field===key)break;
      columnWidths[field]=Math.round(cell.getBoundingClientRect().width);
    }
    columnWidths[key]=Math.max(minColumnWidth,Math.min(maxColumnWidth,Math.round(value)));
    grip.setAttribute("aria-valuenow",columnWidths[key]);layoutColumns(shown);
  }
  cell.append(grip);
  columnGrips.observe(cell);
  cell.title="Click to sort; drag left or right to move "+label;
  let drag;
  grip.onfocus=()=>grip.setAttribute("aria-valuenow",width());
  grip.onpointerdown=e=>{
    if(e.button!==0 || !e.isPrimary || drag)return;
    drag={id:e.pointerId,x:e.clientX,start:width()};
    grip.setPointerCapture(e.pointerId);
  };
  grip.onpointermove=e=>{
    if(drag?.id!==e.pointerId)return;
    const dx=e.clientX-drag.x;
    if(!drag.moved && Math.abs(dx)<1)return;
    drag.moved=true;resize(drag.start+dx);
  };
  grip.onlostpointercapture=run(async()=>{
    const moved=drag?.moved;drag=null;
    if(moved)await saveColumnSetting("columnWidths",JSON.stringify(columnWidths));
  });
  grip.onkeydown=run(async e=>{
    if(e.key!=="ArrowLeft" && e.key!=="ArrowRight")return;
    e.preventDefault();resize(width()+(e.key==="ArrowLeft"?-8:8));await saveColumnSetting("columnWidths",JSON.stringify(columnWidths));
  });
}
function headers(){
  finishColumnMove();
  columnGrips.disconnect();
  const shown=fields.filter(f=>columns.has(f[0]));
  layoutColumns(shown);$("head").replaceChildren();
  for(const [key,label] of shown){const b=document.createElement("button");b.dataset.field=key;
     const text=document.createElement("span");text.className="columnLabel";text.textContent=label;
     const indicator=document.createElement("span");indicator.className="sortIndicator";indicator.setAttribute("aria-hidden","true");indicator.textContent=sort===key?(direction===1?"▲":"▼"):"";
     b.append(text,indicator);
     const cell=document.createElement("div");cell.className="columnHeading";cell.setAttribute("role","columnheader");
     if(sort===key)cell.setAttribute("aria-sort",direction===1?"ascending":"descending");else cell.removeAttribute("aria-sort");
     b.onclick=run(async()=>{
      direction=sort===key?-direction:1;sort=key;
      if(section==="Songs" && !listId){
        songSort=sort;songDirection=direction;
        const value=songSort+"|"+songDirection;
        sortSaved=sortSaved.catch(()=>{}).then(()=>call("setting",{id:"songSort",value}));
        await Promise.all([sortSaved,firstSongs()]);
      }else if(listId)await firstSongs();else refreshView();
    });
    cell.append(b);configureColumnResize(cell,key,label,shown);$("head").append(cell);}
}
$("head").oncontextmenu=e=>{e.preventDefault();popup(fields.map(([key,label])=>[(columns.has(key)?"✓ ":"")+label,async()=>{
  if(columns.has(key)&&columns.size>1)columns.delete(key);else columns.add(key);
  await call("setting",{id:"columns",value:[...columns].join("|")});headers();render();
}]),e.clientX,e.clientY);};
function searchWords(value){return value.trim().toLowerCase().split(/\s+/u).filter(Boolean);}
const letterIndex=$("letterIndex"), lettersToggle=$("lettersToggle");
let lettersOpen=false, letterSource=null, letterRequest, letterOffsets={}, letterJump=0, pendingLetter=null;
function localLetterOffsets(){
  const offsets={};
  visible.forEach((track,i)=>{
    const value=sort==="artist" ? track.albumArtistDisplay : sort==="filePath" ? track.parts?.[0]?.file : track[sort||"title"];
    const key=sort==="artist" || sort==="artistDisplay" ? (value||"").replace(/^the /i,"") : value;
    const letter=(key||"").trimStart().normalize("NFD").charAt(0).toUpperCase();
    if(/^[A-Z]$/.test(letter) && !(letter in offsets))offsets[letter]=i;
  });
  return offsets;
}
function setLetterOffsets(offsets){
  letterOffsets=offsets;
  for(const button of letterIndex.children)button.disabled=!(button.textContent in offsets);
}
async function updateLetterIndex(){
  const supports=["","artist","artistDisplay","title","album","genre","format","filePath"].includes(sort);
  lettersToggle.hidden=grid.hidden;
  lettersToggle.disabled=!supports;
  const open=lettersOpen && supports && !grid.hidden;
  letterIndex.hidden=!open;
  lettersToggle.setAttribute("aria-expanded",String(open));
  lettersToggle.title=supports ? (open?"Hide":"Show")+" letter index" : "Sort by a text column to jump by letter";
  lettersToggle.setAttribute("aria-label",lettersToggle.title);
  const key=open ? (ranged() ? (connected && songPages.size ? songRequest : null) : visible) : null;
  if(key===letterSource)return;
  letterRequest?.abort();letterRequest=null;pendingLetter=null;letterSource=key;setLetterOffsets({});
  letterIndex.removeAttribute("aria-busy");
  if(key===null)return;
  if(!ranged()){setLetterOffsets(localLetterOffsets());return;}
  const request=new AbortController();letterRequest=request;
  letterIndex.setAttribute("aria-busy","true");
  for(const button of letterIndex.children)button.disabled=false;
  try{
    const offsets=listId ? await call("playlistLetters",{id:playlistView,extra:sort,descending:direction<0,value:rangeQuery},request.signal) :
      await call("songLetters",songsParams(rangeQuery,rangeField),request.signal);
    if(!request.signal.aborted)setLetterOffsets(offsets);
  }catch(error){if(!request.signal.aborted){setLetterOffsets({});$("status").textContent=error.message;}}
  finally{
    if(letterRequest===request){
      letterRequest=null;
      letterIndex.removeAttribute("aria-busy");
      pendingLetter?.click();pendingLetter=null;
    }
  }
}
lettersToggle.onclick=()=>{lettersOpen=!lettersOpen;void updateLetterIndex();};
for(const letter of "ABCDEFGHIJKLMNOPQRSTUVWXYZ"){
  const button=document.createElement("button");
  button.textContent=letter;button.setAttribute("aria-label","Jump to "+letter);button.disabled=true;
  button.onclick=run(async()=>{
    if(letterRequest){pendingLetter=button;return;}
    const index=letterOffsets[letter],view=letterSource,jump=++letterJump;
    if(index===undefined)return;
    if(ranged() && !trackAt(index))await songPage(index-index%songPageSize);
    if(view!==letterSource || jump!==letterJump || !trackAt(index))return;
    grid.scrollTop=index*rowHeight;limeTrackPage=index;select(index,{});render();
  });
  letterIndex.append(button);
}
function sortedRows(){
  const words=searchWords($("search").value), key=sort==="length"?"duration":sort;
  const rows=words.length?source.filter(t=>words.every(w=>[t.title,t.artistDisplay,t.artist,t.album,t.genre,t.filePath].some(s=>s?.toLowerCase().includes(w)))):source.slice();
  if(key==="artist" || key==="artistDisplay"){
    const artistKey=row=>((key==="artist"?row.albumArtistDisplay:row[key])||"").replace(/^the /i,"");
    rows.sort((a,b)=>direction*collator.compare(artistKey(a),artistKey(b)) ||
      collator.compare(a.album||"",b.album||"") || a.disc-b.disc || a.number-b.number ||
      collator.compare(a.title,b.title) || collator.compare(a.id,b.id));
  }else if(sort==="filePath")rows.sort((a,b)=>direction*collator.compare(a.parts?.[0]?.file||"",b.parts?.[0]?.file||""));
  else if(sort==="addedAt")rows.sort((a,b)=>direction*((a.addedAt??-Infinity)-(b.addedAt??-Infinity)));
  else if(sort)rows.sort((a,b)=>direction*(typeof a[key]==="number"?a[key]-b[key]:collator.compare(a[key]||"",b[key]||"")));
  return rows;
}
function refreshView(){
  visible=sortedRows();resetRows();updateShuffleButton();
}
function ranged(){return inSongs() || !!listId;}
function rowCount(){return ranged()?songCount:visible.length;}
function resetRows(){
  clearTrackDrag();
  selection.clear();anchor=cursor=-1;grid.scrollTop=0;$("spacer").style.height=rowCount()*rowHeight+"px";headers();render();
}
let downloadScope="", downloadView=0, downloadRequest, downloadedIds=new Set(), downloadRevision=0;
async function refreshDownloadMarkers(){
  const revision=++downloadRevision, data=await call("downloadedIds");
  if(revision!==downloadRevision || data.scope!==downloadScope)return;
  downloadedIds=new Set(data.ids);
  render();drawPlayerRows();
}
function markDownloaded(cell,track){
  if(!downloadedIds.has(track.id) || (track.offlineScope && track.offlineScope!==downloadScope))return;
  const icon=document.createElement("i");
  icon.className="downloadMarker";icon.title="Downloaded on this device";
  icon.setAttribute("role","img");icon.setAttribute("aria-label",icon.title);
  cell.prepend(icon);
}
let playlistView="",rangeQuery="",rangeField="",artistProgress="",searchFailure="",pendingSearch;
let radioCursor="", radioCategory="";
let radioView=0, radioQueue="", stationName="", sonicQueue=false,radioLimit=0,radioRemaining=0;
function inQueue(){return section==="Up Next" && !listId;}
let navPage=null, navPageRequest, navConfigured=false, navGeneration=0;
const groupIds=["plexSource","localSource","navSource"];
function isNav(track){return track?.id?.startsWith("nav:")===true;}
function navMedia(kind,id){return "/nav-media/"+kind+"/"+encodeURIComponent(id);}
function initializeSources(config){
  $("plexSource").hidden=!config.hasPlex;
  $("localSource").hidden=!(config.hasLocalMusic || config.hasLocalPlaylists);
  navConfigured=!!config.navAddress;
  $("navSource").hidden=!navConfigured;
  const collapsed=new Set((config.sourceGroups||"").split("|"));
  for(const id of groupIds){
    const group=$(id);
    group.open=!collapsed.has(id);
    group.ontoggle=run(()=>call("setting",{id:"sourceGroups",value:groupIds.filter(key=>!$(key).open).join("|")}));
  }
}
async function navRead(action,params={},signal){
  const generation=navGeneration;
  try{
    const result=await call(action,params,signal);
    if(generation===navGeneration)$("navState").textContent="";
    return result;
  }catch(error){
    if(!signal?.aborted && generation===navGeneration)$("navState").textContent=error.offline?"Offline":"Unavailable";
    throw error;
  }
}
async function refreshNavStations(){
  const generation=navGeneration, stations=await navRead("navStations");
  if(generation!==navGeneration)return;
  $("navRadio").hidden=!stations.length;
}
async function openNav(kind="library",id="",name="Navidrome library"){
  show("Navidrome",[],"",{navPage:{kind,id,name}});
  $("heading").textContent=name;
  const request=new AbortController();
  navPageRequest=request;
  const message="Loading "+name+"…";
  $("status").textContent=message;
  try{
    const action=kind==="radio"?"navStations":kind==="playlist"?"navPlaylist":"navSongs";
    const rows=await navRead(action,{id},request.signal);
    if(request.signal.aborted)return;
    source=rows;
    if(kind==="library"){sort="artist";direction=1;void refreshNavStations().catch(()=>{});}
    refreshView();
  }finally{
    if(navPageRequest===request){navPageRequest=null;if($("status").textContent===message)$("status").textContent="";}
  }
}
$("navLibrary").onclick=run(()=>openNav());
$("navRadio").onclick=run(()=>openNav("radio","","Navidrome radio"));
$("navPlaylists").ontoggle=run(async()=>{
  if(!$("navPlaylists").open)return;
  const generation=navGeneration, lists=await navRead("navPlaylists");
  if(generation!==navGeneration)return;
  $("navLinks").replaceChildren(...lists.map(list=>{
    const button=document.createElement("button");
    button.className="nav";button.textContent=button.title=list.name;button.dataset.id=list.id;
    button.onclick=run(()=>openNav("playlist",list.id,list.name));
    return button;
  }));
});
$("addSource").onclick=run(async()=>{
  const kind=await ask("Add source",{choices:[{id:"plex",name:"Plex"},{id:"local",name:"Local audio files"},{id:"nav",name:"Navidrome"}]});
  if(kind==="plex")return connectToPlex();
  if(kind==="local"){if(await call("addLocalFiles"))await openLocal();return;}
  const address=await ask("Navidrome server URL",{value:"https://"});
  const username=await ask("Navidrome username",{value:""});
  const password=await ask("Navidrome password",{value:"",secret:true,confirmLabel:"Connect"});
  await call("navConnect",{id:address,value:username,extra:password});
  ++navGeneration;navConfigured=true;
  $("navLinks").replaceChildren();$("navPlaylists").open=false;
  $("navSource").hidden=false;$("navSource").open=true;
  $("navRadio").hidden=true;
  await openNav();
});

let localPage="", localPlaylistId="", creditPage=null, creditBack=null, creditRequest;
function librarySearchSource(){
  if(inSongs())return "plex";
  if(localPage==="Local library")return "local";
  if(navPage?.kind==="library")return "nav";
  return "";
}
let searchWrite=Promise.resolve(),lastSearchValue="",searchEdits=0,restoringSearch=false;
let creditParentSearch=null;
function searchSnapshot(firstRow){
  const query=$("search").value;
  return librarySearchSource() && query.trim()?{source:librarySearchSource(),query,field:$("filter").value,firstRow,sort,direction}:null;
}
function saveLibrarySearch(firstRow=grid.scrollTop/rowHeight,clear=false){
  if(!downloadScope || (!librarySearchSource() && !creditPage) || restoringSearch)return;
  const snapshot=creditPage?{credit:creditPage,parent:creditParentSearch,filter:releaseFilter,expanded:releasesExpanded,
    all:artistAllTracks,scroll:$("artistPane").scrollTop,query:$("search").value,firstRow}:searchSnapshot(firstRow);
  const value=!clear && snapshot?JSON.stringify(snapshot):"";
  if(value===lastSearchValue)return;
  lastSearchValue=value;
  const id=downloadScope;
  searchWrite=searchWrite.catch(()=>{}).then(()=>call("saveLibrarySearch",{id,value})).catch(()=>{lastSearchValue=null;});
}
function show(name,rows,id="",options={}){
  if(name==="Up Next" && !id && remote)rows=castTracks;
  if(!options.credit && (creditPage || $("search").value))saveLibrarySearch(0,true);
  if(navPageRequest){navPageRequest.abort();navPageRequest=null;$("status").textContent="";}
  creditRequest?.abort();creditRequest=null;
  artistOverview=null;artistAllTracks=false;
  $("artistPane").hidden=$("artistTracks").hidden=true;
  $("trackLibrary").classList.remove("artistView");
  navPage=options.navPage??null;
  $("navLibrary").classList.toggle("active",navPage?.kind==="library");
  $("navRadio").classList.toggle("active",navPage?.kind==="radio");
  for(const button of $("navLinks").children)button.classList.toggle("active",button.dataset.id===navPage?.id);
  localPage=options.localPage||"";localPlaylistId=options.playlist||"";
  creditPage=options.credit||null;creditBack=options.back||null;
  $("creditBack").hidden=!creditBack;
  $("localActions").hidden=!localPage;
  $("localLibrary").classList.toggle("active",localPage==="Local library");
  highlightLocalPlaylist();
  ++downloadView;
  $("downloadList").hidden=name!=="Downloads" || !!id;
  $("downloads").classList.toggle("active",name==="Downloads" && !id);
  $("removeDownloadList").hidden=true;
  $("downloadPlaylist").hidden=!id;
  limeTrackPage=0;
  if(playlistView)void call("closePlaylist",{id:playlistView}).catch(()=>{});
  playlistView="";clearTimeout(searchDelay);
  ++radioView;songCount=0;rangeQuery="";rangeField="";resetSongRequests();
  const browsing=name==="Radio" && !id;
  $("importMusic").hidden=$("filter").hidden=name!=="Songs" || !!id;
  $("radioPane").hidden=!browsing;grid.hidden=browsing;$("search").hidden=browsing;
  $("radio").classList.toggle("active",browsing);
  section=name;listId=id;source=rows;const songs=name==="Songs" && !id;sort=songs?songSort:"";direction=songs?songDirection:1;$("queueBack").hidden=!(inQueue()&&stationName&&!remote);$("heading").textContent=inQueue()&&stationName&&!remote?stationName+" · Up Next":name;$("search").value="";
  updateShuffleButton();
  $("songs").classList.toggle("active",name==="Songs");$("queue").classList.toggle("active",name==="Up Next");
  for(const b of $("lists").children)b.classList.toggle("active",b.dataset.id===id);refreshView();
}
function isLocal(track){return !!track?.id?.startsWith("local-");}
function creditFor(track,field){
  if(!track?.id || (!isNav(track) && !isLocal(track) && (!connected || track.offlineScope && track.offlineScope!==downloadScope)))return null;
  let kind="Artist", id=track.artistId, name=track.albumArtistDisplay;
  if(field==="album"){kind="Album";id=track.albumId;name=track.album;}
  else if(field==="artistDisplay" && track.artistDisplay && track.artistDisplay.toLowerCase()!==name?.toLowerCase()){
    kind="Performer";id=name=track.artistDisplay;
  }
  return id && name ? {value:kind,id,extra:name,local:isLocal(track)} : null;
}
function returnToPage(){
  const nav=navPage,credit=creditPage,back=creditBack,local=localPage,p=localPlaylistId,sectionName=section,playlistId=listId;
  const download=$("downloadList").value,query=$("search").value,field=$("filter").value;
  const firstRow=grid.scrollTop/rowHeight, savedSort=sort, savedDirection=direction;
  const artistState=artistOverview ? {filter:releaseFilter,expanded:releasesExpanded,all:artistAllTracks,scroll:$("artistPane").scrollTop} : null;
  return async()=>{
    const view=radioView+1;
    if(credit)await openCredit(credit,back,artistState);
    else if(nav)await openNav(nav.kind,nav.id,nav.name);
    else if(local)await openLocal(local,p);
    else if(playlistId)await playlist({id:playlistId,name:sectionName});
    else if(sectionName==="Downloads")await openDownloads(download);
    else if(sectionName==="Up Next")show("Up Next",queue);
    else if(sectionName==="Radio")await browseRadio();
    else await openSongs();
    if(view!==radioView)return;
    if(query || savedSort!==sort || savedDirection!==direction){
      $("search").value=query;$("filter").value=field;
      sort=savedSort;direction=savedDirection;
      if(ranged())await firstSongs();else refreshView();
    }
    if(view!==radioView || !firstRow)return;
    const index=Math.floor(firstRow);
    if(ranged() && !exactCount && index>=rowCount())await songPage(index-index%songPageSize);
    if(view===radioView){grid.scrollTop=firstRow*rowHeight;render();}
  };
}
async function openCredit(credit,back=returnToPage(),state=null){
  if(!credit)return;
  if(!creditPage)creditParentSearch=searchSnapshot(grid.scrollTop/rowHeight);
  if(creditPage && ["value","id","local"].every(k=>creditPage[k]===credit[k]))back=creditBack;
  show(credit.value==="Performer"?"Artist":credit.value,[],"",{credit,back});
  $("heading").textContent=credit.extra;
  const request=new AbortController();
  creditRequest=request;
  try{
    const isArtist=credit.value!=="Album";
    const result=isNav(credit)?await navRead(isArtist?"navArtist":"navAlbum",{id:credit.id},request.signal):await call(isArtist?"artistOverview":"creditTracks",credit,request.signal);
    if(creditRequest!==request)return;
    source=isArtist?result.tracks:result;
    if(isArtist){
      artistOverview=result;
      releaseFilter=state?.filter||"all";releasesExpanded=!!state?.expanded;
      displayArtist(!!state?.all);
      $("artistPane").scrollTop=state?.scroll||0;
    }
    $("search").value=state?.query||"";
    refreshView();grid.scrollTop=(state?.firstRow||0)*rowHeight;$("creditBack").focus();
    saveLibrarySearch();
  }finally{if(creditRequest===request)creditRequest=null;}
}
let artistOverview=null, releaseFilter="all", releasesExpanded=false, artistAllTracks=false;
const releaseFilters=[["all","Popular releases"],["Album","Albums"],["short","Singles and EPs"],["Compilation","Compilations"]];
function displayArtist(allTracks){
  artistAllTracks=allTracks;
  grid.hidden=!allTracks;$("artistPane").hidden=allTracks;void updateLetterIndex();
  $("trackLibrary").classList.toggle("artistView",!allTracks);
  const toggle=$("artistTracks");
  toggle.hidden=false;toggle.textContent=allTracks?"Artist overview":"All tracks";
  if(allTracks)return;
  const popular=artistOverview.popular.map(id=>source.find(t=>t.id===id)).filter(Boolean);
  $("popularTracks").replaceChildren(...popular.map((track,i)=>{
    const row=document.createElement("li"),button=document.createElement("button");
    const rank=document.createElement("small"),title=document.createElement("span"),length=document.createElement("time");
    rank.textContent=i+1;title.textContent=track.title;length.textContent=track.length;
    button.setAttribute("aria-label","Play "+track.title);
    button.onclick=run(async()=>{
      if(remote)return sendToSpeaker(castTarget,castInstance,popular,0,i);
      resetPlaybackOrder();radioQueue=stationName=radioCursor="";sonicQueue=false;
      replaceQueue(popular.slice(),i);await start(track);
    });
    button.append(rank,title,length);row.append(button);return row;
  }));
  $("popularEmpty").hidden=popular.length>0;
  $("popularEmpty").textContent=creditPage.local?"Play this artist’s tracks to see your most played here.":"No popularity data for this artist yet.";
  $("releaseFilters").replaceChildren(...releaseFilters.map(([key,label])=>{
    const button=document.createElement("button");button.dataset.kind=key;
    button.textContent=key==="all" && !popular.length?"Recent releases":label;
    button.onclick=()=>{releaseFilter=key;releasesExpanded=false;drawReleases();saveLibrarySearch();};
    return button;
  }));
  drawReleases();
}
function drawReleases(){
  const all=artistOverview.releases;
  const matches=all.filter(r=>releaseFilter==="all" || (releaseFilter==="short"?["Single","EP"].includes(r.kind):r.kind===releaseFilter));
  if(releaseFilter!=="all")matches.sort((a,b)=>b.year-a.year || collator.compare(a.title,b.title));
  const visible=releaseFilter==="all" && !releasesExpanded?matches.slice(0,4):matches;
  for(const button of $("releaseFilters").children)button.setAttribute("aria-pressed",!releasesExpanded && button.dataset.kind===releaseFilter);
  $("allReleases").hidden=!releasesExpanded && visible.length===all.length;
  $("allReleases").textContent=releasesExpanded?"Show less":"Show all";
  $("allReleases").setAttribute("aria-expanded",String(releasesExpanded));
  $("releaseEmpty").hidden=matches.length>0;$("releaseEmpty").textContent="No releases in this category.";
  $("releaseCards").replaceChildren(...visible.map(release=>{
    const card=document.createElement("button"),art=document.createElement("span");
    art.className="releaseArt";art.setAttribute("aria-hidden","true");
    art.textContent=release.title.trim().slice(0,1);
    if(release.cover){
      const image=new Image();image.alt="";image.loading="lazy";
      image.onerror=()=>image.remove();image.src=isNav(release)?navMedia("cover",release.cover):release.cover;art.append(image);
    }
    const title=document.createElement("strong"),caption=document.createElement("small");
    title.textContent=release.title;caption.textContent=release.caption;card.title=release.title;
    card.append(art,title,caption);
    card.onclick=run(()=>openCredit({id:release.id,extra:release.title,value:"Album",local:creditPage.local}));
    return card;
  }));
}
$("artistPane").onscroll=()=>{if(artistOverview)saveLibrarySearch();};
$("artistTracks").onclick=()=>{if(artistAllTracks && $("search").value){$("search").value="";refreshView();}displayArtist(!artistAllTracks);render();saveLibrarySearch();};
$("allReleases").onclick=()=>{releaseFilter="all";releasesExpanded=!releasesExpanded;drawReleases();saveLibrarySearch();};
$("creditBack").onclick=run(()=>creditBack?.());
function creditText(container,track,field,label){
  const credit=creditFor(track,field);
  if(!credit){container.textContent=label;return;}
  const link=document.createElement("button");link.className="creditLink";link.textContent=label;
  link.title="Open "+(credit.value==="Album"?"album":"artist")+" · "+credit.extra;
  link.onclick=run(e=>{
    if(e.shiftKey||e.ctrlKey||e.metaKey)return;
    e.stopPropagation();return openCredit(credit);
  });
  container.replaceChildren(link);
}
let localListRequest;
function savedLocalPlaylists(){
  if(!localListRequest){
    const request=call("localPlaylists").then(lists=>{
      if(request!==localListRequest)return lists;
      $("localLinks").replaceChildren(...lists.map(playlist=>{
        const button=document.createElement("button");
        button.className="nav";button.textContent=button.title=playlist.name;button.dataset.id=playlist.id;
        button.onclick=run(()=>openLocal("Local playlists",playlist.id));
        return button;
      }));
      highlightLocalPlaylist();
      return lists;
    }).catch(error=>{if(request===localListRequest)localListRequest=null;throw error;});
    localListRequest=request;
  }
  return localListRequest;
}
function highlightLocalPlaylist(){
  for(const button of $("localLinks").children){
    const active=localPage==="Local playlists" && button.dataset.id===localPlaylistId;
    button.classList.toggle("active",active);
    if(active)button.setAttribute("aria-current","page");else button.removeAttribute("aria-current");
  }
}
async function openLocal(page="Local library",id=""){
  show(page,[],"",{localPage:page,playlist:id});
  const view=radioView;
  if(page==="Local playlists"){
    $("localPlaylists").open=true;
    const lists=await savedLocalPlaylists();
    if(view!==radioView)return;
    const playlist=lists.find(p=>p.id===id) ?? lists[0];
    localPlaylistId=playlist?.id || "";
    $("heading").textContent=playlist?.name ?? page;
    highlightLocalPlaylist();
    if(!localPlaylistId)return;
  }
  const rows=await call("localTracks",{id:localPlaylistId});
  if(view===radioView){if(rows.length || localPlaylistId)$("localSource").hidden=false;source=rows;refreshView();}
}
async function newLocalList(){
  const name=await ask("New local playlist",{value:""});
  const id=await call("createLocalPlaylist",{value:name});
  localListRequest=null;await savedLocalPlaylists();
  return id;
}
async function addLocalSelection(entries=selectedEntries()){
  const tracks=await chosen(entries,true),lists=await savedLocalPlaylists();
  if(tracks.some(t=>!isLocal(t)))throw Error("Choose tracks from the Local library.");
  let id=await ask("Add to local playlist",{choices:[...lists,{id:"new",name:"New local playlist…"}]});
  if(id==="new")id=await newLocalList();
  await call("addLocalMembers",{id,ids:tracks.map(t=>t.id)});
  await openLocal("Local playlists",id);
}
function localActions(){
  return [["Add audio files…",async()=>{if(await call("addLocalFiles"))await openLocal();}],
    ["New local playlist…",async()=>openLocal("Local playlists",await newLocalList())],
    ["Add to local playlist…",selection.size?addLocalSelection:null],
    ...(localPage==="Local playlists" && localPlaylistId?[["Remove from local playlist",selection.size?removePlaylistSelection:null],["Delete local playlist…",async()=>{
      const id=localPlaylistId;
      await ask("Delete local playlist?",{lines:[$("heading").textContent]});
      await call("deleteLocalPlaylist",{id});localListRequest=null;await openLocal("Local playlists");
    }]]:[]),
    ...(localPage==="Local library"?[["Remove from Local library…",selection.size?async()=>{
      const tracks=await chosen(selectedEntries(),true);await ask("Remove from Local library?",{lines:["The audio files will stay on this device."]});
      await call("removeLocalMusic",{ids:tracks.map(t=>t.id)});await openLocal();
    }:null]]:[])];
}
$("localLibrary").onclick=run(()=>openLocal());
$("localPlaylists").ontoggle=run(async()=>{if($("localPlaylists").open)await savedLocalPlaylists();});
$("createLocal").onclick=run(async()=>openLocal("Local playlists",await newLocalList()));
tool("localActions",localActions);
function inSongs(){return section==="Songs" && !listId;}
function resetSongRequests(){
  searchFailure="";
  pendingSearch?.abort();pendingSearch=undefined;
  artistProgress="";
  ++songRequest;
  for(const entry of pendingSongs.values())entry.controller.abort();
  clearTimeout(scrollTimer);scrollTimer=undefined;
  pendingSongs.clear();songPages.clear();songErrors.clear();missingSongs.clear();
}
async function firstSongs(){
  rangeQuery=$("search").value;rangeField=$("filter").value;
  resetSongRequests();songCount=0;source=visible=[];resetRows();
  if(connected && (inSongs() || playlistView))await displaySongPage(0);
}
function songsParams(query,field){
  return {searchField:field,id:songSort,extra:String(songDirection),value:query};
}
function applySongPage(offset,page){
  const end=offset+page.tracks.length;
  exactCount=page.total!=null || !page.more;
  if(inSongs() && !rangeQuery && exactCount)collectionTotal=page.total??end;
  songCount=page.total??(page.more?Math.max(songCount,end+1):end);
  for(const t of page.tracks)t.filePath=t.parts?.[0]?.file??"";
  songPages.set(offset,page.tracks);
  // Keep a small window around the viewport. Explicit selections can be fetched again.
  if(songPages.size>5){
    const top=grid.scrollTop/rowHeight;
    const oldest=[...songPages.keys()].filter(k=>k!==offset).sort((a,b)=>Math.abs(b-top)-Math.abs(a-top))[0];
    songPages.delete(oldest);
  }
  $("spacer").style.height=rowCount()*rowHeight+"px";
}
async function updateSongSearch(){
  clearTimeout(searchDelay);
  pendingSearch?.abort();pendingSearch=undefined;
  if(!inSongs() || !connected)return;
  const query=$("search").value.trim(),field=$("filter").value;
  searchFailure="";
  if(query===rangeQuery.trim() && (!query || field===rangeField)){updateBrowseActivity();return;}
  const request=new AbortController();
  pendingSearch=request;updateBrowseActivity();
  try{
    const page=await call("songs",{offset:0,...songsParams(query,field)},request.signal);
    if(request.signal.aborted)return;
    pendingSearch=undefined;
    resetSongRequests();
    rangeQuery=query;rangeField=field;limeTrackPage=0;songCount=0;
    applySongPage(0,page);
    resetRows();
  }catch(error){
    if(!request.signal.aborted)searchFailure="Couldn’t search tracks. "+error.message;
  }finally{
    if(pendingSearch===request){pendingSearch=undefined;updateBrowseActivity();}
  }
}
async function songPage(offset,viewportOnly=false,revalidate=false){
  if(!revalidate && songPages.has(offset))return songPages.get(offset);
  const existing=pendingSongs.get(offset);
  if(existing){
    if(!viewportOnly)existing.viewportOnly=false;
    return existing.pending;
  }
  songErrors.delete(offset);
  const request=songRequest,controller=new AbortController();
  const params=listId ? {offset,id:playlistView,extra:sort,descending:direction<0,value:rangeQuery} :
    {offset,...songsParams(rangeQuery,rangeField)};
  const pending=call(listId?"playlist":"songs",params,controller.signal).then(page=>{
    if(request!==songRequest || controller.signal.aborted)return [];
    if(revalidate && offset===0 && lettersOpen){letterRequest?.abort();letterSource=null;}
    applySongPage(offset,page);
    render();return page.tracks;
  }).catch(error=>{
    if(controller.signal.aborted || request!==songRequest)return [];
    songErrors.set(offset,error.message);
    throw error;
  }).finally(()=>{
    if(pendingSongs.get(offset)?.controller===controller){
      pendingSongs.delete(offset);
      updateBrowseActivity();
    }
  });
  pendingSongs.set(offset,{pending,controller,viewportOnly});
  updateBrowseActivity();
  return pending;
}
async function displaySongPage(offset,viewportOnly=false,revalidate=false){
  try{await songPage(offset,viewportOnly,revalidate);}
  catch{ /* The range error and retry control are displayed in the library footer. */ }
}
function updateBrowseActivity(){
  let message="", error="";
  retryOffset=undefined;
  if(ranged()){
    const relevant=offset=>missingSongs.has(offset) || offset===0 && grid.scrollTop<songPageSize*rowHeight;
    retryOffset=[...songErrors.keys()].find(relevant);
    if(connectionMessage && inSongs()){
      if(reconnecting || connectionMessage==="Reconnecting to Plex…")message=connectionMessage;
      else error=connectionMessage;
    }
    else if(searchFailure)error=searchFailure;
    else if(retryOffset!==undefined)error=(listId?"Couldn’t load playlist. ":"Couldn’t load tracks. ")+songErrors.get(retryOffset);
    else if(connected && (missingSongs.size || pendingSongs.has(0))){
      if(pendingSongs.has(0) && inSongs() && ["artist","artistDisplay"].includes(songSort) && artistProgress)message=artistProgress;
      else if(!missingSongs.size)message=listId?($("search").value?"Searching playlist…":"Loading playlist…"):songCount?"Refreshing library…":songSort==="artist" || songSort==="artistDisplay"?"Sorting by artist…":"Loading tracks…";
      else{
        const first=Math.min(...missingSongs),last=Math.min(songCount,Math.max(...missingSongs)+songPageSize);
        message="Loading tracks "+(first+1).toLocaleString()+"–"+last.toLocaleString()+"…";
      }
    }
  }
  let notice="";
  if(inSongs() && !error && !connectionMessage){
    if(pendingSearch)notice="Searching tracks…";
    else if(rangeQuery.trim() && songPages.has(0) && songCount===0)notice="No matching tracks.";
  }
  if($("songSearchNotice").textContent!==notice)$("songSearchNotice").textContent=notice;
  if($("browseError").textContent!==error)$("browseError").textContent=error;
  if($("browseMessage").textContent!==message)$("browseMessage").textContent=message;
  $("retrySongs").hidden=(!searchFailure && retryOffset===undefined) || (!!connectionMessage && inSongs());
}
$("retrySongs").onclick=()=>{if(searchFailure)void updateSongSearch();else if(retryOffset!==undefined)void displaySongPage(retryOffset,false,true);};
function openSongs(){show("Songs",[]);return firstSongs();}
function trackAt(index){return ranged()?songPages.get(index-index%songPageSize)?.[index%songPageSize]:visible[index];}
function updateTotals(){
  const count=rowCount(), known=!ranged() || exactCount;
  const useLibraryTotal=(grid.hidden && !artistOverview) || (ranged() && !songPages.size);
  const total=useLibraryTotal?collectionTotal:known?count:Math.max(0,count-1);
  const approximate=!useLibraryTotal && !known;
  $("viewCount").textContent=total==null?"":total.toLocaleString()+(approximate?"+":"")+
    (total===1 && !approximate?" track":" tracks");
}
function render(){
  void updateLetterIndex();
  updateTotals();
  renderLimeTracks();
  updateDetails();
  const start=Math.max(0,Math.floor(grid.scrollTop/rowHeight)-3), end=Math.min(rowCount(),start+Math.ceil(grid.clientHeight/rowHeight)+8);
  const frag=document.createDocumentFragment();const shown=fields.filter(f=>columns.has(f[0]));
  const missing=new Set();
  for(let i=start;i<end;i++){
    const t=trackAt(i),row=document.createElement("div");row.className="row"+(selection.has(i)?" selected":"");if(t)row.dataset.index=i;
    else{row.classList.add("pending");missing.add(i-i%songPageSize);frag.append(row);continue;}
    row.draggable=connected && !isNav(t) && !isLocal(t) && !!t.id;
    if(isCurrentRow(t))row.setAttribute("aria-current","true");
    for(const [key] of shown){
      const cell=document.createElement("span");cell.dataset.field=key;
      if(key==="addedAt"){
        const date=t.addedAt==null?null:new Date(t.addedAt*1000);
        cell.textContent=date && Number.isFinite(date.getTime())?addedDateFormat.format(date):"";
      }else cell.textContent=key==="artist"?t.albumArtistDisplay:key==="filePath"?(t.parts?.[0]?.file??""):(t[key]??"");
      if(["artist","artistDisplay","album"].includes(key))creditText(cell,t,key,cell.textContent);
      if(key===(columns.has("title")?"title":shown[0][0]))markDownloaded(cell,t);
      row.append(cell);
    }
    frag.append(row);
  }
  for(const [offset,entry] of pendingSongs){
    if(entry.viewportOnly && (offset>=end || offset+songPageSize<=start)){
      pendingSongs.delete(offset);
      entry.controller.abort();
    }
  }
  missingSongs=missing;
  for(const offset of songErrors.keys()){
    if(!missing.has(offset) && offset!==0)songErrors.delete(offset);
  }
  // Service the current viewport even while wheel events keep arriving.
  if(connected && scrollTimer===undefined && [...missing].some(offset=>!pendingSongs.has(offset) && !songErrors.has(offset))){
    scrollTimer=setTimeout(()=>{
      scrollTimer=undefined;
      for(const offset of missingSongs){
        if(!pendingSongs.has(offset) && !songErrors.has(offset))void displaySongPage(offset,true);
      }
    },45);
  }
  updateBrowseActivity();
  $("rows").style.transform="translateY("+start*rowHeight+"px)";$("rows").replaceChildren(frag);
}
let scrollFrame;
grid.onscroll=()=>{
  if(scrollFrame===undefined)scrollFrame=requestAnimationFrame(()=>{scrollFrame=undefined;render();if($("search").value || creditPage && !creditRequest)saveLibrarySearch();});
};
new ResizeObserver(render).observe(grid);let searchDelay;
$("search").oninput=()=>{
  searchEdits++;restoringSearch=false;
  if(artistOverview && $("search").value && !artistAllTracks)displayArtist(true);
  saveLibrarySearch(0);
  clearTimeout(searchDelay);
  pendingSearch?.abort();
  searchDelay=setTimeout(run(()=>inSongs()?updateSongSearch():ranged()?firstSongs():refreshView()),180);
};
$("filter").onchange=run(()=>{searchEdits++;restoringSearch=false;saveLibrarySearch(0);return updateSongSearch();});
function indexAt(e){const row=e.target.closest(".row");return row?.hasAttribute("data-index")?Number(row.dataset.index):-1;}
function select(i,e){
  cursor=i;
  if(e.shiftKey&&anchor>=0){selection.clear();for(let j=Math.min(i,anchor);j<=Math.max(i,anchor);j++)selection.add(j);}
  else if(e.metaKey||e.ctrlKey){if(selection.has(i))selection.delete(i);else selection.add(i);anchor=i;}
  else{selection=new Set([i]);anchor=i;}
  for(const row of $("rows").children)row.classList.toggle("selected",selection.has(Number(row.dataset.index)));
  updateDetails();
}
grid.onclick=e=>{const i=indexAt(e);if(i>=0){grid.focus({preventScroll:true});select(i,e);}};
grid.ondblclick=run(async e=>{if(e.target.closest(".creditLink"))return;const i=indexAt(e);if(i>=0){select(i,{});await startSelection();}});
grid.oncontextmenu=e=>{const i=indexAt(e);if(i<0)return;e.preventDefault();if(!selection.has(i))select(i,e);
  if(remote && inQueue() && !trackAt(i)?.id){popup([["Play",remote.available?startSelection:null]],e.clientX,e.clientY);return;}
  if(isNav(trackAt(i))){popup([["Play",startSelection],["Add to queue",addQueue]],e.clientX,e.clientY);return;}
  if(isLocal(trackAt(i))){popup([["Play",startSelection],["Add to queue",addQueue],...localActions()],e.clientX,e.clientY);return;}
  if(section==="Downloads" && !listId){popup([["Play",startSelection],["Add to queue",addQueue],["Remove download…",removeDownloads]],e.clientX,e.clientY);return;}
  popup([["Play",startSelection],["Download selected tracks",()=>downloadMusic()],["Shuffle artist",selection.size===1?()=>shuffle("artist"):null],["Sonically similar radio",selection.size===1?sonicRadio:null],...(remote?[["Play next",()=>addQueue(selectedEntries(),true)]]:[]),["Add to queue",addQueue],["Add to playlist",addList],...edits()],e.clientX,e.clientY);};
function selectedEntries(){
  return [...selection].sort((a,b)=>a-b).map(i=>trackAt(i)??i);
}
async function chosen(entries=selectedEntries(),allowLocal=false){
  const request=songRequest, tracks=[];
  for(const entry of entries){
    const t=typeof entry==="number"?(await songPage(entry-entry%songPageSize))[entry%songPageSize]:entry;
    if(t && !t.id)throw Error("This playlist entry is unavailable.");
    if(!t || request!==songRequest)throw Error("The library view changed. Select the tracks again.");
    if(!allowLocal && (isLocal(t) || isNav(t)))throw Error("Choose tracks from the Plex library.");
    tracks.push(t);
  }
  if(!tracks.length)throw Error("Select tracks first.");
  return tracks;
}
function clearTrackDrag(){
  trackDrag=undefined;
  $("lists").querySelector(".playlistDrop")?.classList.remove("playlistDrop");
}
function startTrackDrag(e){
  const row=e.target.closest("[draggable=true][data-index]");
  if(!row || !connected){e.preventDefault();return;}
  const index=Number(row.dataset.index);
  if(!selection.has(index))select(index,{});
  trackDrag={entries:selectedEntries(),token:crypto.randomUUID()};
  e.dataTransfer.setData(trackDragType,trackDrag.token);
  e.dataTransfer.effectAllowed="copy";
}
$("rows").ondragstart=$("limeTracks").ondragstart=startTrackDrag;
document.addEventListener("dragend",clearTrackDrag);
function isTrackDrag(e){return trackDrag && e.dataTransfer.types.includes(trackDragType);}
$("folders").ondragenter=e=>{if(isTrackDrag(e))$("folders").open=true;};
$("lists").ondragover=e=>{
  const target=e.target.closest("button[data-drop]");
  if(!target || !isTrackDrag(e))return;
  e.preventDefault();e.dataTransfer.dropEffect="copy";target.classList.add("playlistDrop");
};
$("lists").ondragleave=e=>e.target.closest("button")?.classList.remove("playlistDrop");
$("lists").ondrop=run(async e=>{
  const target=e.target.closest("button[data-drop]");
  if(!target || !isTrackDrag(e) || e.dataTransfer.getData(trackDragType)!==trackDrag.token)return;
  e.preventDefault();
  const {entries}=trackDrag;
  clearTrackDrag();
  const tracks=await chosen(entries);
  if(tracks.some(t=>t.offlineScope && t.offlineScope!==downloadScope))throw Error("Select tracks from the connected library.");
  await appendToPlaylist(target.dataset.id,tracks.map(t=>t.id));
});
async function one(){const t=await chosen();if(t.length!==1)throw Error("Select one track.");return t[0];}
function initAudio(){
  const Audio=window.AudioContext||window.webkitAudioContext;
  if(ctx||!Audio)return;
  ctx=new Audio();const src=ctx.createMediaElementSource(audio);
  filters=[120,1000,6500].map(f=>{const b=ctx.createBiquadFilter();b.type="peaking";b.frequency.value=f;b.Q.value=.9;return b;});
  preamp=ctx.createGain();analyser=ctx.createAnalyser();analyser.fftSize=1024;fft=new Uint8Array(analyser.frequencyBinCount);waveform=new Float32Array(analyser.fftSize);
  src.connect(filters[0]);filters[0].connect(filters[1]);filters[1].connect(filters[2]);filters[2].connect(preamp);preamp.connect(analyser);analyser.connect(ctx.destination);
}
async function setTone(){
  const n=++eqSeq,p=await call("eq",{value:eqMode,extra:playing?.genre||""});
  if(n!==eqSeq)return;
  limeBandInputs.forEach((slider,i)=>{slider.value=[p.low,p.mid,p.high][i];});
  $("limePreset").textContent=p.name;
  if(ctx)[p.low,p.mid,p.high].forEach((db,i)=>filters[i].gain.setTargetAtTime(db,ctx.currentTime,.04));
  if(ctx)preamp.gain.setTargetAtTime(p.headroom,ctx.currentTime,.04);
  $("eq").title=eqMode.startsWith("Custom|")?"Custom":eqMode+" · "+p.name;
}
function showCover(url){
  const slot=$("cover");
  if(url && slot.firstElementChild?.getAttribute("src")===url)return;
  slot.replaceChildren();slot.hidden=slot.disabled;
  if(!url)return;
  const img=new Image();
  img.alt="";img.onload=()=>{if(img.parentNode===slot)slot.hidden=false;};
  img.onerror=()=>{img.remove();slot.hidden=slot.disabled;};slot.append(img);img.src=url;
}
let albumExpanded=false, albumTrack=null, albumKey="", albumRequest=null;
let playerTab="queue", playerItems=[], playerIndex=-1, playerCount=0;
let memberKey="", memberRequest=null, members=null, memberFailed=false, castTracks=[], castIndex=-1;
let playerRowHeight=26;
function drawPlayerRows(){
  const scroll=$("playerScroll"), rows=$("playerRows");
  const start=Math.max(0,Math.floor(scroll.scrollTop/playerRowHeight)-2);
  const end=Math.min(playerItems.length,start+Math.ceil(scroll.clientHeight/playerRowHeight)+5);
  const fragment=document.createDocumentFragment();
  for(let i=start;i<end;i++){
    const song=playerItems[i], row=document.createElement("li");
    row.dataset.index=i;
    row.style.top=(i*playerRowHeight)+"px";
    row.setAttribute("aria-posinset",i+1);row.setAttribute("aria-setsize",playerItems.length);
    if(i===playerIndex)row.setAttribute("aria-current","true");
    for(const [name,value] of [["playerIndex",i===playerIndex?"▶":playerTab==="album"&&song.number?song.number:i+1],
        ["playerTitle",song.title],["playerLength",song.length]]){
      const span=document.createElement("span");span.className=name;span.textContent=value||"";if(name==="playerTitle")markDownloaded(span,song);row.append(span);
    }
    fragment.append(row);
  }
  rows.replaceChildren(fragment);
}
function showPlayerRows(items,index,message){
  $("playerMessage").textContent=message;
  if(items===playerItems&&items.length===playerCount&&index===playerIndex)return;
  const follow=items!==playerItems||index!==playerIndex;
  playerItems=items;playerCount=items.length;playerIndex=index;
  const scroll=$("playerScroll");
  $("playerRows").style.height=items.length*playerRowHeight+"px";
  if(follow){
    const y=index*playerRowHeight;
    if(index<0)scroll.scrollTop=0;
    else if(y<scroll.scrollTop||y+playerRowHeight>scroll.scrollTop+scroll.clientHeight)scroll.scrollTop=y;
  }
  drawPlayerRows();
}
async function refreshPlayerList(){
  const open=!$("albumPanel").hidden, key=open?albumTrack.albumId:"";
  if(memberKey!==key||playerTab==="queue"){
    memberRequest?.abort();memberRequest=null;
    if(memberKey!==key){memberKey=key;members=null;memberFailed=false;}
  }
  if(!open){if(playerCount)showPlayerRows([],-1,"");return;}
  if(playerTab==="queue"){
    const items=castDevice?castTracks:queue, at=castDevice?castIndex:queueAt;
    showPlayerRows(items,items[at]?.id===albumTrack.id?at:-1,items.length?"":"Queue is empty.");
    return;
  }
  if(!members){
    if(memberRequest||memberFailed)return;
    showPlayerRows([],-1,"Loading album tracks…");
    const request=new AbortController();memberRequest=request;
    try{
      const songs=await call(isNav(albumTrack)?"navAlbum":"albumSongs",{id:key},request.signal);
      if(memberRequest!==request)return;
      members=songs;
    }catch(error){
      if(memberRequest===request){memberFailed=true;$("playerMessage").textContent="Couldn’t load the album tracks. Select Album to retry.";}
      return;
    }finally{if(memberRequest===request)memberRequest=null;}
  }
  const index=playerItems===members&&members[playerIndex]?.id===albumTrack.id?playerIndex:members.findIndex(t=>t.id===albumTrack.id);
  showPlayerRows(members,index,members.length?"":"No tracks on this album.");
}
for(const [id,tab] of [["playerQueue","queue"],["playerAlbum","album"]]){
  $(id).onclick=()=>{
    playerTab=tab;memberFailed=false;
    $("playerQueue").setAttribute("aria-pressed",String(tab==="queue"));
    $("playerAlbum").setAttribute("aria-pressed",String(tab==="album"));
    $("playerScroll").setAttribute("aria-label",tab==="queue"?"Queue":"Album tracks");
    refreshPlayerList();
  };
}
$("playerRows").ondblclick=run(async event=>{
  const row=event.target.closest("li[data-index]");
  if(!row)return;
  const position=Number(row.dataset.index);
  if(playerTab==="queue")return playQueueTrack(position);
  const selected=playerItems[position];
  if(!selected?.id)return;
  const album=albumTrack.albumId;
  const tracks=await call(isNav(albumTrack)?"navAlbum":"albumQueue",{id:album});
  if(albumTrack?.albumId!==album || playerTab!=="album")return;
  const index=tracks.findIndex(t=>t.id===selected.id);
  if(index<0)throw Error("The album changed. Select the track again.");
  if(castDevice)return sendToSpeaker(castTarget,castInstance,tracks,0,index);
  resetPlaybackOrder();queue=tracks;radioQueue=stationName="";sonicQueue=false;
  if(inQueue())show("Up Next",queue);
  queueAt=index;refreshQueue();await start(selected);
});
async function playQueueTrack(index){
  const tracks=castDevice?castTracks:queue;
  if(remote && tracks[index])return castControl("index",index);
  if(!tracks[index]?.id)throw Error("This queue entry is unavailable.");
  if(castDevice)return sendToSpeaker(castTarget,castInstance,tracks.slice(index),0);
  queueAt=index;refreshQueue();await start(tracks[index]);
}
$("playerScroll").onscroll=drawPlayerRows;
new ResizeObserver(drawPlayerRows).observe($("playerScroll"));
async function refreshAlbum(track){
  albumTrack=track;
  const key=track?.albumId||"", external=!!remote && !!track && !track.id;
  const open=!!(key || external)&&!isLocal(track)&&albumExpanded;
  const button=$("album"), panel=$("albumPanel"), art=$("albumArt"), status=$("albumMessage");
  const label=(open?"Collapse":"Expand")+" Now Playing";
  button.hidden=!track?.album;button.textContent=track?.album||"";
  button.disabled=!creditFor(track,"album");button.title="Open album";
  $("by").disabled=!creditFor(track,"artistDisplay");$("by").title="Open artist";
  $("cover").title=label;$("cover").setAttribute("aria-label",label);
  $("cover").setAttribute("aria-expanded",String(open));
  $("cover").disabled=(!key&&!external)||isLocal(track);$("cover").hidden=$("cover").disabled;panel.hidden=!open;
  $("playerAlbum").disabled=external;
  if(external && playerTab==="album")$("playerQueue").click();
  else refreshPlayerList();
  const imageKey=external?JSON.stringify([remote.artwork,track?.title,track?.album,track?.artistDisplay]):key;
  if(open&&albumKey===imageKey)return;
  albumRequest?.abort();albumRequest=null;albumKey="";
  art.onload=art.onerror=null;art.hidden=true;art.removeAttribute("src");
  if(!open)return;
  const request=new AbortController();albumRequest=request;albumKey=imageKey;
  creditText($("albumName"),track,"album",track.album);$("albumArtist").textContent="";status.textContent="Loading artwork…";
  try{
    const data=external?{title:track.album,artist:track.artistDisplay,artwork:remote.artwork}:
      isNav(track)?{title:track.album,artist:track.artist,artwork:track.thumb?navMedia("cover",track.thumb):null}:await call("albumCover",{id:key},request.signal);
    if(albumRequest!==request)return;
    creditText($("albumName"),albumTrack,"album",data.title||track.album);
    creditText($("albumArtist"),albumTrack,"artist",data.artist);
    if(!data.artwork){status.textContent="No artwork for this album.";return;}
    art.alt="Cover of "+$("albumName").textContent;
    art.onload=()=>{if(request===albumRequest){art.hidden=false;status.textContent="";}};
    art.onerror=()=>{if(request===albumRequest)status.textContent="Couldn’t load the artwork. Close and reopen to retry.";};
    art.src=data.artwork;
  }catch(error){if(request===albumRequest)status.textContent="Couldn’t load the artwork. Close and reopen to retry.";}
}
$("by").onclick=run(()=>openCredit(creditFor(albumTrack,"artistDisplay")));
$("album").onclick=run(()=>openCredit(creditFor(albumTrack,"album")));
$("cover").onclick=()=>{albumExpanded=!albumExpanded;refreshAlbum(albumTrack);};
let openingTrack=null, resumePoint=null, playingScope="", playbackWrite=Promise.resolve(), lastSavedSecond=-1;
function savePlayback(includeQueue=false){
  if(!playing || castDevice || opening || playingScope!==downloadScope)return;
  const seconds=resumePoint?.seconds ?? audio.currentTime;
  if(!Number.isFinite(seconds) || (!includeQueue && Math.floor(seconds)===lastSavedSecond))return;
  const value=includeQueue?JSON.stringify({track:playing,queue,index:queueAt}):"";
  const params={id:playingScope,extra:playing.id,seconds,value};
  lastSavedSecond=Math.floor(seconds);
  playbackWrite=playbackWrite.then(()=>call("savePlayback",params)).catch(()=>{lastSavedSecond=-1;});
}
function restorePlayback(config){
  if(!config.playbackQueue || playing || opening)return;
  let saved,clock;
  try{saved=JSON.parse(config.playbackQueue);clock=JSON.parse(config.playbackClock||"null");}catch{return;}
  if(!saved?.track?.id || !Array.isArray(saved.queue))return;
  replaceQueue(saved.queue,saved.index);
  playingScope=config.scope;
  const seconds=clock?.track===saved.track.id && Number.isFinite(clock.seconds)?clock.seconds:0;
  stagePlayback(saved.track,seconds);
}
function stagePlayback(track,seconds){
  playing=track;resumePoint={seconds};
  $("now").textContent=$("now").title=track.title;
  $("by").textContent=track.artistDisplay||"";
  refreshAlbum(track);showPosition(seconds,track.duration/1000);updateTransport(false);
}
function clearLocalPlayer(){
  clearQueueAudio("release");
  resumePoint=null;
  audio.pause();audio.removeAttribute("src");audio.load();playing=null;clipEnd=null;
  $("now").textContent=$("now").title="Ready to play";$("by").textContent=$("by").title="";
  showCover(null);refreshAlbum(null);updateTransport(false);showPosition(0,0);
  if(navigator.mediaSession)navigator.mediaSession.metadata=null;
}
async function start(track,fromSeconds=0){
  if(castBusy)throw Error("Wait for the player to finish connecting.");
  if(remote)throw Error("Disconnect from Music Assistant before starting local playback.");
  if(castDevice){
    await castControl("stop");
    if(castBusy || castDevice)return;
  }
  ++warmRevision;
  const seq=sequence=Math.max(sequence+1,Date.now());
  opening?.abort();
  const controller=new AbortController(),signal=controller.signal;
  opening=controller;openingTrack=track;resumePoint=null;
  const scopeAtStart=downloadScope;
  audio.pause();audio.removeAttribute("src");audio.load();playing=null;clipEnd=null;
  seekPreview=false;showPosition(0,0);
  $("now").textContent=$("now").title=track.title;
  $("by").textContent=$("by").title=track.artistDisplay||"";
  if(albumTrack?.albumId!==track.albumId)showCover(null);
  refreshAlbum(track);
  const openingMessage="Opening "+track.title+"…";
  $("status").textContent=openingMessage;
  const timer=setTimeout(()=>controller.abort("timeout"),25000);
  const aborted=new Promise((_,reject)=>signal.addEventListener("abort",()=>reject(new Error("Canceled")),{once:true}));
  async function open(){
    initAudio();
    const resume=ctx?.resume();
    if(!isNav(track) && !isLocal(track) && !track.offlineScope && reconnecting && !connected)await reconnecting;
    signal.throwIfAborted();
    if(!isNav(track) && !isLocal(track) && !track.offlineScope && !connected)throw Error("Open Downloads to play saved music offline.");
    const data=isNav(track)?{
      track,cue:{},artwork:track.thumb?navMedia("cover",track.thumb):null,
      url:navMedia(track.navStation?"station":"stream",track.id)+"?play="+seq
    }:await call(isLocal(track)?"prepareLocal":track.offlineScope?"prepareDownload":"prepare",{id:track.id,extra:track.offlineScope||"",play:seq},signal);
    signal.throwIfAborted();
    playing=track.offlineScope?{...data.track,offlineScope:track.offlineScope}:data.track;clipEnd=data.cue.end==null?null:data.cue.end/1000;
    audio.onloadedmetadata=()=>{
      if(seq!==sequence || castDevice || parkingLocal || resumePoint)return;
      const begin=(data.cue.start??0)/1000,end=clipEnd??audio.duration;
      if(begin || fromSeconds>0)audio.currentTime=fromSeconds>begin && fromSeconds<end?fromSeconds:begin;
      showPosition(audio.currentTime,audio.duration);
    };
    audio.src=data.url;audio.volume=Number($("volume").value);
    for(const [id,value] of [["now",playing.title],["by",playing.artistDisplay]]){
      $(id).textContent=$(id).title=value||"";
    }
    showCover(data.artwork);refreshAlbum(playing);
    if(navigator.mediaSession && window.MediaMetadata)
      navigator.mediaSession.metadata=new MediaMetadata({title:playing.title,artist:playing.artistDisplay,album:playing.album});
    await Promise.all([audio.play(),resume]);
    if(seq===sequence && !signal.aborted){
      playingScope=scopeAtStart;
      warmQueue();
      if(isLocal(playing))void call("localPlayed",{id:playing.id}).catch(()=>{});
      if($("status").textContent===openingMessage)$("status").textContent="";
      run(()=>setTone())();
    }
  }
  try{await Promise.race([open(),aborted]);}
  catch(e){
    if(seq!==sequence)return;
    controller.abort();
    clearLocalPlayer();
    throw signal.reason==="timeout"?Error("The source took too long to start this track. Press Play to retry."):e;
  }finally{clearTimeout(timer);if(opening===controller){opening=null;openingTrack=null;savePlayback(true);}}
}
let shuffleOn=false, shuffleBusy=false, playbackRange=null, naturalQueue=null;
let shufflePending=false, shuffleRevision=0, shuffleHistory=[], shuffleHistoryAt=-1, shuffleSeen=new Set();
let shuffleNext=[],warmRevision=0;
const lookahead=3;
function resetShuffleHistory(){
  shuffleHistory=queueAt>=0?[queueAt]:[];shuffleHistoryAt=shuffleHistory.length-1;
  shuffleSeen=new Set(shuffleHistory);
  shuffleNext=[];
}
// Reserve random draws without adding them to the played history until Next.
function upcomingShuffle(){
  if(shuffleHistory[shuffleHistoryAt]!==queueAt)resetShuffleHistory();
  const forward=shuffleHistory.slice(shuffleHistoryAt+1,shuffleHistoryAt+1+lookahead);
  if(forward.length+shuffleNext.length<lookahead){
    const available=queue.map((_,i)=>i).filter(i=>!shuffleSeen.has(i) && !shuffleNext.includes(i));
    while(available.length && forward.length+shuffleNext.length<lookahead)
      shuffleNext.push(available.splice(Math.floor(Math.random()*available.length),1)[0]);
  }
  return forward.concat(shuffleNext).slice(0,lookahead);
}
function clearQueueAudio(value=""){
  ++warmRevision;
  void call("clearQueueAudio",{value}).catch(()=>{});
}
function warmQueue(){
  const revision=++warmRevision;
  const remote=t=>t?.id && !t.offlineScope && !isLocal(t) && !t.navStation;
  if(!playing || playing.navStation || castDevice || resumePoint || playingScope!==downloadScope || queue[queueAt]?.id!==playing.id)return;
  async function upcoming(){
    const range=playbackRange;
    if(range && shufflePending){
      const position=range.positions.get(queue[queueAt]) ?? -1;
      return shuffleOn ? range.peek(lookahead,0,await randomRows(range,position)) : range.peek(lookahead,position+1,null);
    }
    if(shuffleOn && !range)return upcomingShuffle().map(i=>queue[i]);
    const tracks=shufflePending && naturalQueue ? naturalQueue : queue;
    const start=(tracks===queue ? queueAt : Math.max(0,tracks.indexOf(queue[queueAt])))+1;
    const next=tracks.slice(start,start+lookahead);
    if(range && next.length<lookahead)next.push(...await range.peek(lookahead-next.length));
    return next;
  }
  void upcoming().then(tracks=>{
    if(revision!==warmRevision || castDevice)return;
    return call("warmQueue",{id:playingScope,ids:tracks.filter(remote).map(t=>t.id)});
  }).catch(()=>{}); // A prediction or page read must never interrupt playback.
}
let queueStep=Promise.resolve();
function resetPlaybackOrder(){
  shuffleRevision++;warmRevision++;
  playbackRange?.close();playbackRange=null;naturalQueue=null;shufflePending=false;
  resetShuffleHistory();
  updateShuffleButton();
}
function updateShuffleButton(){
  const button=$("shuffle");
  const on=remote?remote.shuffle:shuffleOn;
  button.title=on?"Turn shuffle off":"Turn shuffle on";
  button.setAttribute("aria-label",button.title);
  button.setAttribute("aria-pressed",String(on));
  button.disabled=shuffleBusy || castBusy || (remote!=null && !remote.available);
}
function rangeKey(){
  return JSON.stringify([listId,rangeQuery,sort,direction,rangeQuery?rangeField:""]);
}
async function captureRange(){
  const key=rangeKey(), playlistId=listId;
  const params=playlistId?{extra:sort,descending:direction<0,value:rangeQuery}:
    songsParams(rangeQuery,rangeField);
  const pages=new Map(songPages), count=songCount, exact=exactCount && pages.size>0;
  if(playlistId)params.id=await call("openPlaylist",{id:playlistId});
  const range=new PlaybackRange(key,count,exact,pages,
    offset=>call(playlistId?"playlist":"songs",{...params,offset}),
    ()=>{if(playlistId)void call("closePlaylist",{id:params.id}).catch(()=>{});});
  try{if(!pages.size)await range.page(0);}catch(error){range.close();throw error;}
  return range;
}
function randomRows(range,current){
  // Share the pending order between speculative reads and the first real Next.
  if(range.plan?.revision===shuffleRevision && range.plan.current===current)return range.plan.order;
  const order=range.shuffleOrder(count=>call("shuffleQueue",{value:range.key,ids:Array.from({length:count},(_,i)=>String(i))}),current);
  range.plan={revision:shuffleRevision,current,order};
  order.catch(()=>{if(range.plan?.order===order)range.plan=null;});
  return order;
}
async function shuffledTracks(tracks,key){
  if(tracks.some(t=>isNav(t)||isLocal(t))){
    const shuffled=tracks.slice();
    for(let i=shuffled.length-1;i>0;i--){
      const j=Math.floor(Math.random()*(i+1));
      [shuffled[i],shuffled[j]]=[shuffled[j],shuffled[i]];
    }
    return shuffled;
  }
  const order=await call("shuffleQueue",{value:key,ids:tracks.map(t=>t.id)});
  return order.map(i=>tracks[i]);
}
function replaceQueue(tracks,at){
  shuffleRevision++;
  queue=tracks;queueAt=at;
  resetShuffleHistory();
  if(inQueue())source=remote?castTracks:queue;
  refreshQueue();
}
async function shuffle(kind){
  if(shuffleBusy)return;
  if(remote && !kind)return castControl("shuffle",remote.shuffle?0:1);
  if(!kind){
    shuffleRevision++;shuffleOn=!shuffleOn;shufflePending=true;resetShuffleHistory();updateShuffleButton();
    warmQueue();
    return;
  }
  shuffleBusy=true;updateShuffleButton();
  try{
    const view=radioView,artist=await one();
    const tracks=await call("shuffleCollection",{value:"artist",id:artist.artistId});
    if(view!==radioView)return;
    if(remote)return sendToSpeaker(castTarget,castInstance,tracks,0);
    resetPlaybackOrder();
    naturalQueue=tracks.slice().sort((a,b)=>collator.compare(a.album,b.album)||a.disc-b.disc||a.number-b.number);
    shuffleOn=true;
    radioQueue=stationName=radioCursor="";sonicQueue=false;
    replaceQueue(tracks,0);await start(queue[0]);
  }finally{shuffleBusy=false;updateShuffleButton();}
}
$("shuffle").onclick=run(()=>shuffle());
async function startSelection(){
  if(castBusy)throw Error("Wait for the player to finish connecting.");
  if(remote && inQueue())return playQueueTrack(castTracks.indexOf(selectedEntries()[0]));
  let tracks=await chosen(selectedEntries(),true);
  if(remote){
    const target=castTarget,instance=castInstance;
    const result=await speakerSelection(tracks);
    if(target===castTarget && instance===castInstance)return sendToSpeaker(target,instance,result.tracks,0,result.index);
    return;
  }
  if(inQueue()){queueAt=queue.indexOf(tracks[0]);await start(tracks[0]);return;}
  if(tracks[0]?.offlineScope || isNav(tracks[0]) || isLocal(tracks[0]) || creditPage){
    resetPlaybackOrder();radioQueue=stationName=radioCursor="";sonicQueue=false;
    const ordered=tracks.length===1?visible.slice():tracks;
    replaceQueue(ordered,ordered.indexOf(tracks[0]));shufflePending=true;resetShuffleHistory();await start(tracks[0]);return;
  }
  if(ranged() && tracks.length===1){
    const index=[...selection][0], range=await captureRange();
    range.positions.set(tracks[0],index);
    try{
      range.sequential(index);
      const offset=index-index%songPageSize;
      if(index+1<offset+(range.pages.get(offset)?.length ?? 0))tracks.push(...await range.nextBatch());
    }catch(error){range.close();throw error;}
    resetPlaybackOrder();playbackRange=range;
  }else{
    resetPlaybackOrder();
  }
  radioQueue=stationName=radioCursor="";sonicQueue=false;
  replaceQueue(tracks,0);shufflePending=true;resetShuffleHistory();await start(queue[0]);
}
function advance(step){
  if(shuffleBusy || castBusy)return;
  if(remote)return castControl(step>0?"next":"previous");
  const tracks=queue, device=castDevice;
  let playback;
  // Resolve queue positions in click order, even across a playlist page or radio boundary.
  // Opening audio is independent: start() cancels a superseded stream immediately.
  const move=queueStep.then(async()=>{
    if(tracks!==queue || device!==castDevice)return;
    if(device){await castControl(step>0?"next":"previous");return;}
    const track=await advanceQueue(step);
    if(track)playback=start(track);
  });
  queueStep=move.catch(()=>{});
  return move.then(()=>playback);
}
async function advanceQueue(step){
  const revision=shuffleRevision,tracks=queue,at=queueAt;
  const stale=()=>revision!==shuffleRevision || tracks!==queue || at!==queueAt;
  if(shufflePending){
    if(playbackRange){
      const range=playbackRange,current=queue[queueAt],position=range.positions.get(current) ?? -1;
      const order=shuffleOn ? await randomRows(range,position) : null;
      if(stale() || range!==playbackRange)return;
      if(order){range.order=order;range.cursor=0;range.plan=null;}
      else range.sequential(position);
      queue.splice(queueAt+1);
    }else if(naturalQueue && !shuffleOn){
      const current=queue[queueAt];replaceQueue(naturalQueue,Math.max(0,naturalQueue.indexOf(current)));naturalQueue=null;
    }
    shufflePending=false;
  }
  if(shuffleOn && !playbackRange){
    if(shuffleHistory[shuffleHistoryAt]!==queueAt)resetShuffleHistory();
    if(step<0){
      if(shuffleHistoryAt<=0)return;
      queueAt=shuffleHistory[--shuffleHistoryAt];return queue[queueAt];
    }
    if(shuffleHistoryAt+1<shuffleHistory.length){
      queueAt=shuffleHistory[++shuffleHistoryAt];return queue[queueAt];
    }
    upcomingShuffle();
    if(shuffleNext.length){
      queueAt=shuffleNext.shift();
      shuffleSeen.add(queueAt);shuffleHistory.push(queueAt);shuffleHistoryAt++;
      return queue[queueAt];
    }
    if(!radioQueue || sonicQueue){audio.pause();return;}
  }
  const n=shuffleOn && !playbackRange && step>0 ? queue.length : queueAt+step;
  if(n===queue.length && playbackRange){
    const range=playbackRange,batch=await range.nextBatch();
    if(stale() || range!==playbackRange || n!==queueAt+step)return;
    queue.push(...batch);refreshQueue();
  }
  if(n===queue.length && radioQueue && !sonicQueue && radioRemaining>0 && queue.length){
    const id=radioQueue, last=radioCursor || queue.at(-1).queueItem;
    const more=await call("continueRadio",{id,value:last,trackCount:radioLimit});
    if(stale() || id!==radioQueue)return;
    const anchor=more.findIndex(t=>t.queueItem===last), seen=new Set(queue.map(t=>t.queueItem));
    const fresh=anchor<0?[]:more.slice(anchor+1).filter(t=>t.queueItem&&!seen.has(t.queueItem)).slice(0,radioRemaining);
    if(fresh.length){
      const ordered=shuffleOn?await shuffledTracks(fresh,stationName):fresh;
      if(stale() || id!==radioQueue)return;
      if(naturalQueue)naturalQueue.push(...fresh);
      queue.push(...ordered);radioCursor=fresh.at(-1).queueItem;
      radioRemaining-=fresh.length;
    }else radioRemaining=0;
    refreshQueue();
  }if(n<0||n>=queue.length){if(step>0)audio.pause();return;}queueAt=n;
  if(shuffleOn && !playbackRange){shuffleSeen.add(n);shuffleHistory.push(n);shuffleHistoryAt=shuffleHistory.length-1;}
  return queue[n];}
function refreshQueue(){
  if(queue[queueAt]?.id===playing?.id)savePlayback(true);
  updateShuffleButton();
  refreshInspectorQueue();
  if(!$("albumPanel").hidden&&playerTab==="queue")refreshPlayerList();
  if(!inQueue())return;
  if(sort||$("search").value){refreshView();return;}
  visible=(remote?castTracks:queue).slice();$("spacer").style.height=rowCount()*rowHeight+"px";render();
}
async function addQueue(entries=selectedEntries(),next=false){
  const t=await chosen(entries,true);
  if(remote)return castControl(next?"next":"add",0,t);
  queue.push(...t);if(naturalQueue)naturalQueue.push(...t);
  $("status").textContent="Added "+t.length+" to Up Next";
  shuffleNext=[];refreshQueue();warmQueue();
}
async function resumeAudio(){
  if(castBusy)return;
  if(castDevice)return castControl("play");
  if(resumePoint && playing){
    const track=playing,point=resumePoint,scope=playingScope;
    try{return await start(track,point.seconds);}
    catch(error){
      if(!playing && !opening && scope===downloadScope)stagePlayback(track,point.seconds);
      throw error;
    }
  }
  if(playing && audio.error)return start(playing);
  if(!playing){
    if(selection.size)return startSelection();
    if(queue.length){queueAt=Math.max(0,queueAt);return start(queue[queueAt]);}
    return;
  }
  const generation=castGeneration,track=playing;
  await ctx?.resume();
  if(generation!==castGeneration || castBusy || castDevice || playing!==track || resumePoint)return;
  try{await audio.play();}
  catch(error){if(generation===castGeneration)throw error;}
}
function toggleAudio(){
  if(castBusy)return;
  if(remote)return castControl(castPlaying?"pause":"play");
  if(castDevice)return castControl("toggle");
  if(audio.paused)return resumeAudio();
  audio.pause();
}
$("prev").onclick=run(()=>advance(-1));$("next").onclick=run(()=>advance(1));$("play").onclick=run(toggleAudio);
if(navigator.mediaSession){
  const handlers={play:resumeAudio,pause:()=>{if(!castBusy)return castDevice?castControl("pause"):audio.pause();},previoustrack:()=>advance(-1),nexttrack:()=>advance(1)};
  for(const [action,handler] of Object.entries(handlers)){
    try{navigator.mediaSession.setActionHandler(action,run(handler));}catch(e){if(e.name!=="NotSupportedError")throw e;}
  }
}
function nowPlayingTrack(){return castDevice?castTracks[castIndex]:playing;}
function currentTrackId(){return nowPlayingTrack()?.id;}
function isCurrentRow(t){return remote && inQueue()?t===castTracks[castIndex]:!!t?.id && t.id===currentTrackId();}
function markPlaying(){
  updateDetails();
  renderLimeTracks();
  for(const row of $("rows").children){
    if(isCurrentRow(trackAt(Number(row.dataset.index))))row.setAttribute("aria-current","true");
    else row.removeAttribute("aria-current");
  }
}
function updateTransport(active){
  markPlaying();
  const action=active?"Pause":"Play", button=$("play");
  button.classList.toggle("playing",active);button.setAttribute("aria-label",action);button.title=action+" (Space)";
  if(navigator.mediaSession)navigator.mediaSession.playbackState=active?"playing":"paused";
}
function setVolume(){
  const slider=$("volume"), percent=Math.round(Number(slider.value)*100)+"%";
  if(!remote)audio.volume=Number(slider.value);
  slider.style.setProperty("--fill",percent);
  slider.setAttribute("aria-valuetext",percent);slider.title="Volume "+percent;
}
$("volume").oninput=()=>{previewVolume=!!remote;setVolume();};setVolume();
$("volume").onchange=run(()=>{previewVolume=false;if(remote)return castControl("volume",Math.round($("volume").valueAsNumber*100));});
$("volume").onpointercancel=()=>{previewVolume=false;};
const seekBar=$("seek");
let seekPreview=false;
function showPosition(position,duration){
  const total=Number.isFinite(duration)?duration:0;
  $("clock").textContent=time(position);
  seekBar.max=total;seekBar.value=position;
  seekBar.disabled=total<=0 || !!castDevice && !remote?.canSeek;
  seekBar.setAttribute("aria-valuetext",time(position)+" of "+time(total));
  seekBar.style.setProperty("--fill",(total>0?100*position/total:0)+"%");
}
seekBar.oninput=()=>{
  if(parkingLocal)return;
  if(remote){seekPreview=true;showPosition(seekBar.valueAsNumber,remote.duration);return;}
  if(!playing || castDevice)return;
  seekPreview=true;showPosition(seekBar.valueAsNumber,resumePoint?playing.duration/1000:audio.duration);
};
seekBar.onchange=run(()=>{
  seekPreview=false;
  if(parkingLocal)return;
  if(remote)return castControl("seek",seekBar.valueAsNumber);
  if(resumePoint){resumePoint.seconds=seekBar.valueAsNumber;savePlayback(true);return;}
  if(playing && !castDevice && Number.isFinite(audio.duration))audio.currentTime=seekBar.valueAsNumber;
});
seekBar.onpointercancel=()=>{seekPreview=false;if(!castDevice)showPosition(audio.currentTime,audio.duration);};
audio.ontimeupdate=()=>{if(castDevice || parkingLocal)return;
  if(resumePoint)return;
  savePlayback();
  if(!seekPreview)showPosition(audio.currentTime,audio.duration);
  if(clipEnd!==null && !audio.ended && audio.currentTime>=clipEnd){clipEnd=null;audio.pause();run(()=>advance(1))();}};
audio.onended=run(()=>{if(castDevice || parkingLocal || resumePoint || !playing || !audio.ended)return;updateTransport(false);return advance(1);});
audio.onwaiting=()=>{if(!castDevice && !parkingLocal && !resumePoint && playing && !opening && !audio.paused)$("status").textContent="Buffering audio…";};
audio.onerror=()=>{
  if(castDevice || parkingLocal || resumePoint || !audio.error || !audio.getAttribute("src"))return;
  updateTransport(false);
  $("status").textContent=audio.error.code===2?"Audio stream interrupted. Press Play to retry.":
    audio.error.code===3?"Couldn’t decode this track.":"Couldn’t open this audio stream.";
};
function applyMeter(style){
  meterStyle=style;displayLimeView();$("bars").hidden=style==="Off";
  restartVisualizer();
}
function restartVisualizer(){
  cancelAnimationFrame(frame);
  if(!audio.paused&&meterStyle!=="Off")frame=requestAnimationFrame(bars);
}
function drawBands(canvas,style){
  const scale=window.devicePixelRatio||1;
  const w=Math.max(1,Math.round(canvas.clientWidth*scale)),h=Math.max(1,Math.round(canvas.clientHeight*scale));
  if(canvas.width!==w||canvas.height!==h){canvas.width=w;canvas.height=h;}
  const c=canvas.getContext("2d");c.clearRect(0,0,w,h);
  let ink=spectrumInk;
  if(currentTheme==="LimeWireframe"){
    ink=c.createLinearGradient(0,0,w,0);
    ink.addColorStop(0,"#81ff94");ink.addColorStop(.35,"#ffda51");
    ink.addColorStop(.65,"#ff8847");ink.addColorStop(1,"#69caff");
  }
  c.fillStyle=ink;
  if(style==="Oscilloscope"){
    analyser.getFloatTimeDomainData(waveform);
    let start=1;
    while(start<256 && !(waveform[start-1]<=0 && waveform[start]>0))start++;
    c.beginPath();
    for(let i=0;i<128;i++){
      const x=i*w/127, y=h*(.5-.46*Math.max(-1,Math.min(1,waveform[start+i*4]*2)));
      if(i===0)c.moveTo(x,y);else c.lineTo(x,y);
    }
    c.strokeStyle=ink;c.lineWidth=1.75*scale;c.globalAlpha=.9;c.lineJoin="round";c.stroke();return;
  }
  analyser.getByteFrequencyData(fft);
  const bandWidth=currentTheme==="Bitstream 98"?8:4;
  const bands=Math.max(2,Math.min(fft.length,Math.floor(canvas.clientWidth/bandWidth)));
  const mirror=style==="Mirrored peaks",levels=8,slot=w/bands,step=h/(mirror?2*levels:levels);
  for(let i=0;i<bands;i++){
    const bin=Math.max(1,Math.round((fft.length-1)**(i/(bands-1))));
    const lit=Math.round(fft[bin]*levels/255);
    const left=Math.round(i*slot), width=Math.max(1,Math.round((i+.78)*slot)-left);
    // Spread the LED columns into the fan molded into the original visor.
    const fan=currentTheme==="LimeWireframe" && style==="Pixel spectrum";
    if(fan){
      c.save();
      c.translate(w*.15+left*.70,h*.85);
      c.transform(1,0,(.5-i/(bands-1))*.85, .85,0,0);
      c.translate(-left,-h);
    }
    for(let j=0;j<lit;j++){
      const top=Math.round((mirror?h/2:h)-(j+1)*step),height=Math.max(1,Math.round(step*.8));
      c.globalAlpha=.54+.42*(j+1)/levels;
      if(style==="Dot matrix"){
        c.beginPath();c.arc(left+slot/2,top+step/2,Math.min(slot,step)*.35,0,Math.PI*2);c.fill();
      }else{
        c.fillRect(left,top,width,height);
        if(mirror)c.fillRect(left,h-top-height,width,height);
      }
    }
    if(fan)c.restore();
  }
}
function bars(ts){
  if(audio.paused||meterStyle==="Off"||!analyser)return;
  if(ts-lastFrame>=50){
    lastFrame=ts;drawBands($("bars"),meterStyle);
  }
  frame=requestAnimationFrame(bars);
}
audio.onplaying=()=>{
  if(castDevice || parkingLocal || resumePoint){audio.pause();return;}
  if(audio.paused || !playing)return;
  if(!opening)warmQueue();
  if($("status").textContent==="Buffering audio…")$("status").textContent="";
  updateTransport(true);cancelAnimationFrame(frame);frame=requestAnimationFrame(bars);
};
audio.onpause=()=>{if(!audio.paused)return;if(!castDevice)updateTransport(false);cancelAnimationFrame(frame);const c=$("bars");c.getContext("2d").clearRect(0,0,c.width,c.height);};
async function playlist(p){
  show(p.name,[],p.id);
  const version=radioView;
  const view=await call("openPlaylist",{id:p.id});
  if(version!==radioView){await call("closePlaylist",{id:view});return;}
  playlistView=view;
  await firstSongs();
}
async function openDownloads(id=""){
  const request=++downloadView, data=await call("downloads",{id});
  if(request!==downloadView)return;
  downloadScope=data.scope;
  show("Downloads",data.tracks.map(t=>({...t,offlineScope:data.scope})));
  const select=$("downloadList");
  select.replaceChildren(new Option("All downloaded tracks",""),...data.playlists.map(p=>new Option(p.name,p.id)));
  select.value=id;
  $("removeDownloadList").hidden=!id;
  $("viewCount").textContent=data.tracks.length+" tracks";
}
async function downloadMusic(playlist){
  if(!connected)throw Error("Connect to Plex to download music.");
  if(downloadRequest)throw Error("A download is already in progress.");
  const ids=playlist?[]:(await chosen()).map(t=>t.id);
  $("status").textContent=playlist?"Downloading "+playlist.name+"…":"Downloading selected tracks…";
  const request=new AbortController();downloadRequest=request;$("cancelDownload").hidden=false;
  try{
    const count=await call("download",{ids,id:playlist?.id||"",value:playlist?.name||"",extra:downloadScope},request.signal);
    $("status").textContent=count+" "+(count===1?"track":"tracks")+" available in Downloads.";
  }catch(error){
    if(!request.signal.aborted)throw error;
    $("status").textContent="Download canceled. Completed tracks are available in Downloads.";
  }finally{downloadRequest=null;$("cancelDownload").hidden=true;await refreshDownloadMarkers();}
}
async function removeDownloads(){
  const tracks=await chosen(), id=$("downloadList").value;
  await ask("Remove "+tracks.length+" downloaded "+(tracks.length===1?"track":"tracks")+" from this device?",{confirmLabel:"Remove downloads"});
  await call("removeDownloads",{ids:tracks.map(t=>t.id),extra:tracks[0].offlineScope});
  await refreshDownloadMarkers();await openDownloads(id);
}
$("cancelDownload").onclick=()=>downloadRequest?.abort();
$("removeDownloadList").onclick=run(async()=>{
  const select=$("downloadList"),id=select.value;
  await ask("Remove the downloaded playlist “"+select.selectedOptions[0].text+"”?",{lines:["Tracks you downloaded separately or in another playlist stay on this device."],confirmLabel:"Remove download"});
  await call("removeDownloadList",{id,extra:downloadScope});await refreshDownloadMarkers();await openDownloads();
});
$("downloads").onclick=run(()=>openDownloads());
$("downloadList").onchange=run(()=>openDownloads($("downloadList").value));
$("downloadPlaylist").onclick=run(()=>downloadMusic({id:listId,name:section}));
async function loadLists(){lists=await call("playlists");$("lists").replaceChildren();for(const p of lists){
  const b=document.createElement("button");
  b.title=p.name;
  if(!p.smart)b.dataset.drop="";
  b.textContent=p.name;b.dataset.id=p.id;b.onclick=run(()=>playlist(p));b.oncontextmenu=e=>{e.preventDefault();e.stopPropagation();popup([["Download playlist",()=>downloadMusic(p)],["New playlist",newList],["Remove playlist",async()=>{await ask("Remove "+p.name+"?");await call("removeList",{id:p.id});await reload();}]],e.clientX,e.clientY);};$("lists").append(b);}}
async function newList(){const value=await ask("New playlist",{value:""});await call("newList",{value});$("folders").open=true;await loadLists();}
async function addList(entries){const ids=(await chosen(entries)).map(t=>t.id);await loadLists();
  let id=await ask("Add to playlist",{choices:[...lists,{id:"new",name:"New playlist…"}]});
  if(id==="new"){const value=await ask("New playlist",{value:""});id=await call("newList",{value});await loadLists();}
  await appendToPlaylist(id,ids);}
async function appendToPlaylist(id,ids){
  const name=lists.find(p=>p.id===id)?.name??"playlist";
  $("status").textContent="Adding to "+name+"…";
  try{await call("addList",{id,ids});}
  finally{if(listId===id)await refreshOpenPlaylist();}
  $("status").textContent="Added "+ids.length+(ids.length===1?" track to ":" tracks to ")+name;
}
$("folders").oncontextmenu=e=>{e.preventDefault();popup([["New playlist",newList]],e.clientX,e.clientY);};
$("songs").onclick=run(openSongs);$("queue").onclick=()=>show("Up Next",queue);
let castDevice="", castTarget="", castInstance="";
function setCastIcon(){
  const button=$("cast");
  button.classList.toggle("casting",!!castDevice);
  button.title=castDevice?"Casting to "+castDevice:"Cast to a device";
  button.setAttribute("aria-label",button.title);
}
let castTimer,castGeneration=0,castVersion=-1,castSeconds=0,castPlaying=false,localCover="";
let parkingLocal=false,pendingTransport=null;
function clearPendingTransport(){
  if(!pendingTransport)return;
  clearTimeout(pendingTransport.timer);
  // A poll can confirm the command before its HTTP response reaches us.
  pendingTransport.controller.abort();
  pendingTransport=null;
}
function renderCastTransport(statusChanged){
  const pending=pendingTransport;
  if(remote?.available){
    if(pending)$("status").textContent=(pending.playing?"Resuming on ":"Pausing on ")+castDevice+"…";
    else if(remote.stalled)$("status").textContent="Playback stalled on "+castDevice+". Press Play to retry.";
    else if(statusChanged)$("status").textContent=(castPlaying?"Playing on ":"Paused on ")+castDevice;
  }
  const seconds=pending?pending.seconds:castSeconds;
  if(!seekPreview)showPosition(seconds,remote?.duration>0?remote.duration:nowPlayingTrack()?.duration/1000);
  updateTransport(pending?false:castPlaying);castButtons();
}
function castMetadata(track){
  $("now").textContent=$("now").title=track?.title||(castDevice?"Queue is empty":"Ready to play");
  $("by").textContent=track?.artistDisplay||"";
  if(navigator.mediaSession && window.MediaMetadata)
    navigator.mediaSession.metadata=track?new MediaMetadata({title:track.title,artist:track.artistDisplay,album:track.album}):null;
}
function castButtons(){
  const offline=remote && !remote.available;
  $("prev").disabled=castBusy || !!remote && !remote.canPrevious;
  $("next").disabled=castBusy || !!remote && !remote.canNext;
  $("play").disabled=castBusy || !!pendingTransport || !!offline || !!remote && castPlaying && !remote.canPause;
  $("volume").disabled=!!castDevice && !remote?.canVolume;
  updateShuffleButton();
}
function clearCastDevice(){
  ++castGeneration;clearTimeout(castTimer);
  clearPendingTransport();
  if(!castDevice)return;
  const wasRemote=!!remote;
  castDevice=castTarget=castInstance="";castTracks=[];castIndex=castVersion=-1;remote=null;
  previewVolume=seekPreview=false;
  $("volume").value=audio.volume;setVolume();castButtons();setCastIcon();
  if(wasRemote && inQueue())show("Up Next",queue);
  castMetadata(playing);refreshAlbum(playing);showCover(localCover);updateTransport(!audio.paused);
  showPosition(resumePoint?.seconds??audio.currentTime,resumePoint?playing?.duration/1000:audio.duration);
}
function renderCast(state,started=false){
  if(!state.device){clearCastDevice();$("status").textContent="Casting ended";return;}
  const prior=remote,previous=nowPlayingTrack();
  const statusChanged=started || !prior?.available || prior?.stalled!==state.remote?.stalled || castTarget!==state.target || castPlaying!==state.playing;
  castDevice=state.device;castTarget=state.target;castIndex=state.index;castSeconds=state.seconds;
  castPlaying=state.playing;remote=state.remote;castVersion=state.queueVersion;
  if(state.songs)castTracks=state.songs;
  if(inQueue() && (state.songs || prior && !remote)){
    source=remote?castTracks:queue;refreshView();
    $("heading").textContent=remote?"Up Next":stationName?stationName+" · Up Next":"Up Next";
    $("queueBack").hidden=!!remote || !stationName;
  }
  const track=nowPlayingTrack();
  if(previous!==track || prior?.artwork!==remote?.artwork || !prior){
    castMetadata(track);refreshAlbum(track);
    showCover(track?.id?"/artwork/cast-"+encodeURIComponent(track.id):remote?.artwork);
    if(!track?.id && remote)updateDetails(true);
  }
  if(remote){
    if(!previewVolume){$("volume").value=remote.volume/100;setVolume();}
    if(!remote.available)$("status").textContent=castDevice+" is unavailable. "+state.status;
  }else{$("volume").value=audio.volume;setVolume();}
  if(pendingTransport && (!remote?.available || castPlaying===pendingTransport.playing))clearPendingTransport();
  renderCastTransport(statusChanged);setCastIcon();
}
let castPoll=0,assistantCommands;
function watchCast(generation,delay=pendingTransport?250:remote?300:2000){
  if(!castDevice || generation!==castGeneration)return;
  const poll=++castPoll,target=castTarget,instance=castInstance;
  const current=()=>poll===castPoll && generation===castGeneration && target===castTarget && instance===castInstance;
  clearTimeout(castTimer);
  castTimer=setTimeout(run(async()=>{
    if(!current())return;
    try{
      const state=await call("castState",{play:castVersion});
      if(!current() || remote && state.device && state.target!==target)return;
      // Let the pending stop response complete a move back to this computer.
      if(!state.device && assistantCommands?.generation===generation && assistantCommands.leaving)return;
      renderCast(state);
    }catch(error){if(current() && !pendingTransport)throw error;}
    finally{if(current())watchCast(generation);}
  }),delay);
}
function checkCastTracks(tracks){
  if(!tracks.length || tracks.some(t=>!t.id || isNav(t) || isLocal(t) || t.offlineScope && t.offlineScope!==downloadScope))
    throw Error("Choose tracks from the connected Plex library to cast.");
}
async function castControl(action,value=0,songs=null){
  if(!castDevice || castBusy)return;
  if(songs)checkCastTracks(songs);
  const target=castTarget,instance=castInstance,assistant=!!remote;
  const generation=assistant?castGeneration:++castGeneration;
  const current=()=>generation===castGeneration && target===castTarget && instance===castInstance;
  // Let an exit reach the router without waiting for a slow play/pause HTTP reply.
  if(assistant && (action==="stop" || action==="disconnect"))clearPendingTransport();
  let pending;
  if(assistant && (action==="pause" || action==="play")){
    const playing=action==="play";
    if(pendingTransport || !remote.available || playing===castPlaying || !playing && !remote.canPause)return;
    pending=pendingTransport={playing,seconds:castSeconds,controller:new AbortController()};
    const timeout=playing && remote.flowPlayer?25000:8000;
    pending.timer=setTimeout(()=>{
      if(!current() || pendingTransport!==pending)return;
      clearPendingTransport();renderCastTransport(true);
      $("status").textContent=castDevice+" didn’t confirm playback. Try again.";
      watchCast(generation,0);
    },timeout);
    renderCastTransport(false);watchCast(generation,250);
  }
  async function send(){
    if(!current() || pending && pendingTransport!==pending)return;
    const state=await call(songs?"castEnqueue":"castControl",{id:action,seconds:value,songs,
      extra:target,value:instance,play:castVersion},pending?.controller.signal);
    if(!current() || pending && pendingTransport!==pending || assistant && state.device && state.target!==target)return;
    renderCast(state);
    if(songs)$("status").textContent="Added "+songs.length+" to "+castDevice;
    if(action==="stop")$("status").textContent="Casting stopped";
    if(action==="disconnect")$("status").textContent="Disconnected. Playback stays on the player.";
    return true;
  }
  if(!assistant){
    clearTimeout(castTimer);
    try{return await send();}finally{watchCast(generation);}
  }
  // Commands share the route generation, not the lifetime of any individual poll.
  if(assistantCommands?.generation!==generation || assistantCommands.target!==target || assistantCommands.instance!==instance)
    assistantCommands={generation,target,instance,tail:Promise.resolve(),leaving:false};
  const commands=assistantCommands;
  const result=commands.tail.then(async()=>{
    if(!current())return;
    commands.leaving=action==="stop" || action==="disconnect";
    try{return await send();}
    catch(error){
      if(!current() || pending && pendingTransport!==pending)return;
      if(pending){clearPendingTransport();renderCastTransport(true);}
      throw error;
    }
    finally{
      commands.leaving=false;
      if(current())watchCast(generation,100);
    }
  });
  commands.tail=result.catch(()=>{});
  return result;
}
async function returnHere(){
  if(!remote?.available || !nowPlayingTrack()?.id || castBusy)return;
  const tracks=castTracks.filter(t=>t.id),at=tracks.indexOf(nowPlayingTrack()),seconds=castSeconds;
  if(!await castControl("stop") || castDevice)return;
  await start(tracks[at],seconds);
  if(castDevice || playing?.id!==tracks[at].id)return;
  resetPlaybackOrder();radioQueue=stationName=radioCursor="";sonicQueue=false;
  replaceQueue(tracks,at);warmQueue();
}
async function speakerSelection(tracks){
  if(tracks.length!==1)return {tracks,index:0};
  const selected=tracks[0];
  if(listId){
    const request=songRequest,offset=[...selection][0],id=listId;
    $("status").textContent="Loading playlist…";
    const result=await call("castPlaylist",{id,offset,value:rangeQuery,extra:sort,descending:direction<0});
    const match=result.tracks[result.index];
    if(request!==songRequest || listId!==id || !selection.has(offset) || match?.id!==selected.id || match.playlistItem!==selected.playlistItem)
      throw Error("The playlist changed. Select the track again.");
    return result;
  }
  if(creditPage && visible.includes(selected))return {tracks:visible.slice(),index:visible.indexOf(selected)};
  return {tracks,index:0};
}
async function castQueue(){
  if(!connected)throw Error("Connect to Plex to cast music.");
  const tracks=queue.length?queue.slice(Math.max(0,queueAt)):await chosen();
  if(!tracks.length)throw Error("Choose a track to cast.");
  $("status").textContent="Looking for Google Cast devices…";
  const {devices:choices,instance}=await call("castDevices");
  if(!choices.length)throw Error("No Google Cast devices found. Check that your speaker is on the same network.");
  const id=await ask("Play on Google Cast",{choices});
  const seconds=playing?.id===tracks[0].id?audio.currentTime:0;
  await sendToSpeaker(id,instance,tracks,seconds);
}
async function choosePlayer(id,instance){
  if(!connected)throw Error("Connect to Plex to cast music.");
  const target=castTarget;
  let tracks=castDevice?castTracks:queue,index=castDevice?castIndex:Math.max(0,queueAt);
  if(!tracks.length){
    const selected=await chosen();
    ({tracks,index}=id.startsWith("ma:")?await speakerSelection(selected):{tracks:selected,index:0});
  }
  if(castTarget!==target || !tracks[index])throw Error("The queue changed. Choose a player again.");
  const seconds=castDevice?castSeconds:playing?.id===tracks[index].id?resumePoint?.seconds??audio.currentTime:0;
  await sendToSpeaker(id,instance,tracks,seconds,index);
}
async function sendToSpeaker(id,instance,tracks,seconds,index=0){
  if(castBusy || opening)throw Error("Wait for the current track or player to load.");
  if(id===castTarget && remote && !remote.available)throw Error("This player is unavailable.");
  const assistant=id.startsWith("ma:");
  if(!assistant){tracks=tracks.slice(index);index=0;}
  checkCastTracks(tracks);
  const generation=++castGeneration;
  clearPendingTransport();clearTimeout(castTimer);
  castBusy=true;parkingLocal=assistant && !castDevice;
  try{
    castButtons();
    $("status").textContent="Connecting to speaker…";
    const localSeconds=resumePoint?.seconds??audio.currentTime;
    if(parkingLocal){
      audio.pause();seekPreview=false;updateTransport(false);
      savePlayback(true);
    }
    const state=await call("castStart",{id,songs:tracks,seconds,offset:index,extra:instance});
    if(generation!==castGeneration)return;
    if(assistant && (state.target!==id || !state.device || !state.remote))throw Error("Couldn’t connect to the selected player.");
    if(state.target!==id)return;
    if(!castDevice)localCover=$("cover").firstElementChild?.getAttribute("src")||"";
    castInstance=instance;castTracks=tracks;seekPreview=previewVolume=false;
    audio.pause();
    if(assistant){
      if(playing)resumePoint={seconds:localSeconds};
      audio.onloadedmetadata=null;audio.removeAttribute("src");audio.load();clipEnd=null;
    }
    renderCast(state,true);
    if(!assistant)$("status").textContent="Playing on "+castDevice;
  }finally{parkingLocal=castBusy=false;castButtons();watchCast(generation);}
}
tool("cast",()=>[
  ["Google Cast…",castQueue],
  ["AirPlay via Mac Sound output…",()=>call("soundOutput")],
  ...(castDevice?[[castDevice,null],["Resume on speaker",()=>castControl("play")],["Pause on speaker",()=>castControl("pause")],
    ["Previous on speaker",()=>castControl("previous")],["Next on speaker",()=>castControl("next")],["Stop casting",()=>castControl("stop")]]:[])
]);
const legacyCast=$("cast").onclick;
let discovery=0;
$("cast").onclick=async event=>{
  if(!assistantEnabled)return legacyCast(event);
  const request=++discovery,button=$("cast"),rect=button.getBoundingClientRect();
  const open=entries=>popup(entries,rect.left,rect.bottom+2,button);
  function controls(){
    const available=!castBusy && (!remote || remote.available);
    const command=(action,enabled=true,value=0)=>available && enabled?()=>castControl(action,value):null;
    return [
      ...(castDevice?[
        [(available?"Connected to ":"Unavailable: ")+castDevice,null,"provider"],
        [castPlaying?"Pause on speaker":"Resume on speaker",command(castPlaying?"pause":"play",!pendingTransport && (!castPlaying || !remote || remote.canPause))],
        ["Previous on speaker",command("previous",!remote || remote.canPrevious)],
        ["Next on speaker",command("next",!remote || remote.canNext)],
        ...(remote?[
          [remote.muted?"Unmute":"Mute",command("mute",remote.canMute,remote.muted?0:1)],
          [(remote.shuffle?"✓ ":"")+"Shuffle",command("shuffle",true,remote.shuffle?0:1)],
          ...["off","one","all"].map((mode,i)=>[(remote.repeat===mode?"✓ ":"")+"Repeat "+mode,command("repeat",true,i)]),
          ["Play on this computer",available && nowPlayingTrack()?.id?returnHere:null],
          ["Disconnect",castBusy?null:()=>castControl("disconnect")]
        ]:[]),
        ["Stop casting",command("stop")]
      ]:[]),
      ["AirPlay via Mac Sound output…",()=>call("soundOutput")]
    ];
  }
  open([...controls(),["Looking for players…",null]]);
  const current=()=>request===discovery && popupTrigger===button && assistantEnabled;
  try{
    const {instance,devices,status}=await call("castDevices");
    if(!current())return;
    const entries=controls();
    const canCast=connected && !castBusy && (castDevice?nowPlayingTrack()?.id:queue.length || selection.size);
    if(!canCast && !castDevice)entries.push(["Choose a Plex track to cast.",null]);
    for(const provider of ["Chromecast","Music Assistant"]){
      entries.push([provider,null,"provider"]);
      const group=devices.filter(d=>d.provider===provider);
      if(!group.length)entries.push([provider==="Music Assistant" && status!=="Connected"?status:"No devices found",null]);
      for(const d of group){
        const active=castTarget===d.id;
        entries.push([(active?"✓ ":"")+d.name+(d.available?"":" · Unavailable"),
          canCast && d.available && !active?()=>choosePlayer(d.id,instance):null,active?"activePlayer":""]);
      }
    }
    open(entries);
  }catch(error){if(current())open([...controls(),[error.message,null]]);}
};
function radioButton(label, action) {
  const button=document.createElement("button");
  button.textContent=label;
  button.onclick=run(action);
  return button;
}
async function browseRadio() {
  radioCategory="";
  show("Radio",[]);
  const view=radioView, pane=$("radioPane");
  pane.classList.remove("builder");
  pane.textContent="Loading stations…";
  let stations;
  try { stations=await call("stations"); }
  catch(error) { if(radioView===view)pane.textContent=error.message; return; }
  if(view!==radioView)return;
  pane.replaceChildren();
  stations.forEach((station,index)=>{
    const id=String(index);
    const button=radioButton(station.name,()=>station.kind==="station"
      ? startStation(id,[],view,station.name) : chooseRadio(station,id));
    button.className="station";
    pane.append(button);
  });
  pane.querySelector(".station")?.focus();
}
async function sonicRadio(){
  const track=await one(),view=++radioView;
  await showStation(await call("sonic",{id:track.id}),view,track.title+" Radio",true);
}
async function startStation(id,ids,view,name) {
  await showStation(await call("startRadio",{id,ids}),view,name);
}
async function showStation(result,view,name,sonic=false,shuffled=false){
  if(radioView!==view)return;
  if(!result.tracks.length)throw Error("Plex returned an empty station.");
  if(remote)return sendToSpeaker(castTarget,castInstance,shuffled?result.order.map(i=>result.tracks[i]):result.tracks,0);
  resetPlaybackOrder();if(shuffled)shuffleOn=true;naturalQueue=shuffled?result.tracks:null;
  radioLimit=result.limit;radioRemaining=radioLimit-result.tracks.length;
  radioCursor=result.cursor || result.tracks.at(-1).queueItem;
  queue=shuffled?result.order.map(i=>result.tracks[i]):result.tracks;sonicQueue=sonic;radioQueue=result.id;stationName=name;queueAt=0;
  resetShuffleHistory();updateShuffleButton();
  show("Up Next",queue);grid.focus();select(0,{});
  await start(queue[0]);
}
async function chooseRadio(station,id) {
  radioCategory=id;
  const view=++radioView, pane=$("radioPane");
  const back=radioButton("‹  All stations",browseRadio), title=document.createElement("h2");
  title.textContent=station.name+" · Loading…";
  pane.classList.add("builder");
  pane.replaceChildren(back,title);
  let choices;
  try { choices=await call("radioChoices",{id}); }
  catch(error) { if(view===radioView)title.textContent=error.message; return; }
  if(view!==radioView)return;
  title.textContent=station.name;
  if(!choices.length){pane.append("No choices in this library.");return;}
  const mix=station.kind==="artist"||station.kind==="album", picked=new Map();
  const search=document.createElement("input"), list=document.createElement("div"), seeds=document.createElement("div");
  const actions=document.createElement("div"), count=document.createElement("small");
  search.type="search";search.placeholder="Search "+(mix?station.kind+"s":"stations");
  search.setAttribute("aria-label",search.placeholder);
  list.className="radioChoices";
  list.setAttribute("role","radiogroup");list.setAttribute("aria-label",station.name+" choices");
  let selected;
  const play=radioButton(mix?"Play mix":"Play station",()=>startStation(id,mix?[...picked.keys()]:[selected.id],view,station.name));
  const add=radioButton("Add selection",()=>{
    if(!selected || picked.size>=100)return;
    picked.set(selected.id,selected.name);renderChoices();
  });
  function update(){add.disabled=!selected||picked.size>=100;play.disabled=mix?!picked.size:!selected;}
  function renderChoices(){
    const query=search.value.trim(),words=searchWords(query);
    const matches=choices.filter(c=>!picked.has(c.id)&&words.every(w=>c.name.toLowerCase().includes(w)));
    selected=null;
    list.replaceChildren(...matches.slice(0,250).map(choice=>{
      const row=document.createElement("label"), input=document.createElement("input");
      input.type="radio";input.name="radioChoice";input.value=choice.id;
      input.onchange=()=>{selected=choice;update();};
      row.append(input,document.createTextNode(choice.name));return row;
    }));
    list.scrollTop=0;list.hidden=!matches.length;
    count.textContent=matches.length>250?"Showing 250 of "+matches.length.toLocaleString()+" · Search to narrow":
      matches.length?"":query?"No matches":"All choices selected";
    seeds.replaceChildren(...[...picked].map(([key,name])=>radioButton(name+"  ×",()=>{
      picked.delete(key);renderChoices();
    })));
    update();
  }
  search.oninput=renderChoices;
  seeds.className="seeds";actions.className="radioActions";
  if(mix)actions.append(add);
  actions.append(play);pane.append(search,seeds,count,list,actions);
  renderChoices();search.focus();
}
$("radio").onclick=$("queueBack").onclick=run(browseRadio);
$("folders").ontoggle=run(async()=>{if(connected && $("folders").open)await loadLists();});
let matchLibrary="";
function setSource(result){
  matchLibrary=result?.canEdit?result.libraryInstance:"";
  if(result?.scope && result.scope!==downloadScope){
    const plex=t=>t?.id && !isNav(t) && !isLocal(t) && !t.navStation && !t.offlineScope;
    if(resumePoint || plex(playing) || plex(openingTrack) || queue.some(plex)){
      opening?.abort();clearLocalPlayer();replaceQueue([],-1);
    }
    downloadScope=result.scope;downloadedIds.clear();run(refreshDownloadMarkers)();
  }
  resetPlaybackOrder();
  if(result?.libraryTitle){$("plexSource").hidden=false;$("plexState").textContent="";}
  const source=$("sourceName");
  source.textContent=source.title=result?.libraryTitle??"";
  source.hidden=!source.textContent;
}
async function reload(checkChanges=true){if(checkChanges)await call("refreshSongs");connected=true;collectionTotal=null;$("importMusic").disabled=importing;connectionMessage="";await openSongs();if($("folders").open)await loadLists();}
async function apply(plan){await ask(plan.title,{lines:plan.lines});await call("apply",{id:plan.id});warmQueue();await reload();}
async function review(action){
  const items=await chosen(),ids=items.map(t=>t.id);let value="",extra="";
  if(action==="rename"){const t=await one();value=await ask("Rename file",{value:(t.parts[0]?.file??"").split(/[\\/]/).pop()});}
  if(action==="organize"){value=await ask("Artist folders",{choices:[{id:"album",name:"Album artist"},{id:"track",name:"Track artist"},{id:"custom",name:"One artist folder"}]});
    if(value==="custom")extra=await ask("Artist folder name",{value:items[0].artistDisplay});}
  if(action==="delete")return deleteFromLibrary(ids);
  const plan=await call("review",{id:action,ids,value,extra});
  await ask(plan.title,{lines:plan.lines});
  try{await call("apply",{id:plan.id});}finally{await refreshEditedTracks(false);}
}
async function deleteFromLibrary(ids){
  if(trackOperationBusy){$("editNotice").hidden=false;return;}
  trackOperationBusy=true;
  const scope=downloadScope;
  try{
    const plan=await call("review",{id:"delete",ids});
    await ask(plan.title,{lines:plan.lines,confirmLabel:"Delete from library"});
    const label=ids.length===1?"Deleting the selected track…":"Deleting "+ids.length+" selected tracks…";
    beginTrackReport(label);
    const result=await call("apply",{id:plan.id});
    if(scope!==downloadScope)return;
    const deleted=new Set(result.deleted);
    const summary="Deleted "+deleted.size+(deleted.size===1?" track":" tracks")+" from the Plex library.";
    if(deleted.size){
      if(collectionTotal!==null)collectionTotal=Math.max(0,collectionTotal-deleted.size);
      const keep=t=>t.offlineScope || !deleted.has(t.id);
      const at=queue.slice(0,queueAt+1).filter(keep).length-1;
      if(naturalQueue)naturalQueue=naturalQueue.filter(keep);
      if(playbackRange)for(const id of deleted)playbackRange.deleted.add(id);
      memberRequest?.abort();memberRequest=null;
      if(members)members=members.filter(keep);
      if((playing && !keep(playing)) || (openingTrack && !keep(openingTrack))){
        ++sequence;opening?.abort();clearLocalPlayer();
      }
      replaceQueue(queue.filter(keep),at);
      warmQueue();
      await refreshPlayerList();
      if(ranged() || creditPage){
        const scroll=grid.scrollTop,view=radioView;
        await refreshEditedTracks(false);
        if(view===radioView)grid.scrollTop=scroll;
      }
    }
    const message=result.error?summary+" "+result.error:summary;
    showEditActivity(message,[...plan.lines,message]);
    $("editActivity").open=!!result.error;
  }catch(error){
    if(error.message!=="Canceled"){
      const message="Delete · "+error.message;
      beginTrackReport(message);
    }
  }finally{trackOperationBusy=false;}
}
async function historyAction(action){await apply(await call(action));}
let trackOperationBusy=false;
$("dismissEdit").onclick=()=>{
  $("editActivity").open=false;
  $("editNotice").hidden=true;
  grid.focus();
};

function beginTrackReport(message){
  $("status").textContent="";
  $("editNotice").hidden=false;$("editActivity").open=false;
  showEditActivity(message,[message]);
}

function showEditActivity(summary,steps){
  const panel=$("editActivity");
  if($("editSummary").textContent!==summary)$("editSummary").textContent=summary;
  $("editSteps").replaceChildren(...steps.map(step=>{
    const line=document.createElement("li");line.textContent=step;return line;
  }));
}

async function refreshEditedTracks(invalidate=true,updated){
  if(updated){
    if(playing && !playing.offlineScope && updated[playing.id]){
      playing=updated[playing.id];refreshAlbum(playing);
      if(!castDevice){$("now").textContent=$("now").title=playing.title;$("by").textContent=$("by").title=playing.artistDisplay;}
    }
    for(let i=0;i<queue.length;i++){
      const t=queue[i],replacement=updated[t.id];
      if(replacement && !t.offlineScope)queue[i]={...replacement,queueItem:t.queueItem,playlistItem:t.playlistItem};
    }
    refreshInspectorQueue();
  }
  warmQueue();
  if(invalidate)await call("refreshSongs");
  if(listId)return refreshOpenPlaylist();
  if(creditPage)return openCredit(creditPage,creditBack);
  if(ranged())await firstSongs();else await openSongs();
}

async function refreshOpenPlaylist(){
  const version=radioView,fresh=await call("openPlaylist",{id:listId});
  if(version!==radioView){await call("closePlaylist",{id:fresh});return;}
  const previous=playlistView;
  playlistView=fresh;
  if(previous)await call("closePlaylist",{id:previous});
  if(playlistView===fresh)await firstSongs();
}

async function removePlaylistSelection(){
  const view=radioView, local=localPlaylistId, id=local||listId;
  if(!id || !selection.size)return;
  if(!local && lists.some(p=>p.id===id && p.smart))throw Error("Smart playlist membership is managed by its rules.");
  const tracks=await chosen(selectedEntries(),!!local);
  if(view!==radioView)return;
  if(local){
    await call("removeLocalMembers",{id,ids:tracks.map(t=>t.id)});
    if(view===radioView)await openLocal("Local playlists",id);
    return;
  }
  const entries=new Set(tracks.map(t=>t.playlistItem));
  if([...entries].some(entry=>!entry))throw Error("Select a playlist entry.");
  try{
    for(const value of entries)await call("removeEntry",{id,value});
  }finally{if(view===radioView)await refreshOpenPlaylist();}
}

async function saveTrackEdit(action,id,patch,label){
  if(trackOperationBusy)return;
  trackOperationBusy=true;
  const start="Saving "+label+"…";
  const panel=$("editActivity");
  beginTrackReport(start);
  let timer,watching=true,steps=[],indexed=false,updated;
  async function poll(){
    try{
      const progress=await call("editProgress",{id});
      if(watching && progress.length){
        steps=progress;showEditActivity(steps.at(-1),steps);
      }
    }catch{ /* The save request supplies the final result. */ }
    if(watching)timer=setTimeout(poll,700);
  }
  timer=setTimeout(poll,200);
  try{
    let result;
    try{
      result=await call(action,{id,value:JSON.stringify(patch)});
    }finally{
      watching=false;clearTimeout(timer);
    }
    indexed=result.indexed;updated=result.updated;
    showEditActivity(result.message,[...result.steps,result.message]);
    if(result.pending)panel.open=true;
  }catch(error){
    try{steps=await call("editProgress",{id});}catch{ /* Keep the last received steps. */ }
    const summary="Couldn’t finish saving "+label+". "+error.message;
    showEditActivity(summary,[...steps,summary]);panel.open=true;
  }
  try{await refreshEditedTracks(!indexed,updated);}
  catch(error){$("status").textContent="Couldn’t refresh the track list. "+error.message;}
  finally{trackOperationBusy=false;}
}

async function editMetadata(entries){
  if(trackOperationBusy){$("editNotice").hidden=false;$("editActivity").open=true;return;}
  const tracks=[...new Map((await chosen(entries)).map(t=>[t.id,t])).values()];
  if(tracks.length>1)await ask(`Edit ${tracks.length} tracks?`,{lines:[`Any field you change will apply to all ${tracks.length} tracks.`]});
  const data=await call("metadata",{ids:tracks.map(t=>t.id)});
  const dlg=$("review"),body=$("reviewBody"),rows=[];
  dlg.querySelector("h2").textContent=tracks.length===1?"Edit · "+tracks[0].title:"Edit "+tracks.length+" tracks";
  body.replaceChildren();
  const help=document.createElement("p");help.textContent="Enter one tag per line.";body.append(help);
  const target=document.createElement("select");target.setAttribute("aria-label","Save target");
  target.add(new Option("Plex library","plex"));target.add(new Option("Audio file tags","files"));
  target.options[1].disabled=!data.fileTags;body.append(target);
  const fields=document.createElement("div");body.append(fields);
  const fileFields=[["TITLE","Title","title"],["ALBUMARTIST","Artist","albumArtistDisplay"],["ARTIST","Track artist","artistDisplay"],["ALBUM","Album","album"],
    ["GENRE","Genre","genre"],["DATE","Year","year"],
    ["DISCNUMBER","Disc number","disc"],["TRACKNUMBER","Track number","number"]].map(([key,label,prop])=>{
      const first=tracks[0][prop];return {key,label,value:tracks.every(t=>t[prop]===first)?String(first??""):null};
    });
  const changed=r=>r.input.value!==r.initial;
  const moveNote=document.createElement("p");moveNote.hidden=true;
  fields.before(moveNote);
  function updateSave(){
    $("confirm").disabled=!rows.some(changed);
    const albumArtist=rows.some(r=>["albumArtist","ALBUMARTIST"].includes(r.field.key) && changed(r));
    moveNote.hidden=!albumArtist && !rows.some(r=>r.field.key==="ARTIST" && changed(r));
    $("confirm").textContent=moveNote.hidden?"Save changes":"Save and move files";
    moveNote.textContent=albumArtist?"Changing Artist writes the album-artist tag and moves the selected files. Mixamp will ask for file access if needed.":"Saving moves the selected files to the new artist’s folder and keeps their album subfolders.";
  }
  function draw(){
    fields.replaceChildren();rows.length=0;
    for(const field of target.value==="files"?fileFields:data.fields){
      const row=document.createElement("div"),label=document.createElement("label");
      label.textContent=field.label;
      const input=document.createElement(field.tags?"textarea":"input");
      input.value=field.value??"";input.placeholder=field.value===null?"Mixed values":"";
      input.id="metadata-"+field.key;label.htmlFor=input.id;input.oninput=updateSave;
      row.className="metadataField";row.append(label,input);
      if(field.key==="albumArtist" && !data.fileTags){
        const hint=document.createElement("small");
        hint.id="artistMappingHint";hint.textContent="Editing Artist requires a single MP3, FLAC, or M4A per track.";
        input.readOnly=true;input.setAttribute("aria-describedby",hint.id);row.append(hint);
      }
      fields.append(row);rows.push({field,input,initial:input.value});
    }
    updateSave();
  }
  const remove=document.createElement("button");
  remove.textContent="Delete from library…";remove.style.marginRight="auto";
  $("cancel").before(remove);
  target.onchange=draw;draw();
  dlg.showModal();
  const ok=await new Promise(resolve=>{
    const close=value=>{dlg.oncancel=null;remove.remove();dlg.close();resolve(value);};
    remove.onclick=()=>close("delete");
    $("confirm").textContent="Save changes";$("confirm").onclick=()=>close(true);$("cancel").onclick=()=>close(false);
    dlg.oncancel=e=>{e.preventDefault();close(false);};
  });
  $("confirm").textContent="Continue";$("confirm").disabled=false;
  if(ok==="delete")return deleteFromLibrary(tracks.map(t=>t.id));
  const patch=Object.fromEntries(rows.filter(changed).map(r=>[r.field.key,r.input.value]));
  if(ok && Object.keys(patch).length){
    const label=tracks.length===1?"“"+tracks[0].title+"”":tracks.length+" tracks";
    await saveTrackEdit(target.value==="files"?"saveFileMetadata":"saveMetadata",data.id,patch,label);
  }
}
async function editRange(){const t=await one(),c=await call("readCue",{id:t.id});
    const from=await ask("Start time (blank for beginning)",{value:c.start==null?"":time(c.start/1000)});
    const to=await ask("Stop time (blank for end)",{value:c.end==null?"":time(c.end/1000)});
    const keep=(text,ms)=>ms!=null&&text===time(ms/1000)?text+"."+String(ms%1000).padStart(3,"0"):text;
    const {shared}=await call("cue",{id:t.id,value:keep(from,c.start),extra:keep(to,c.end),expectedCue:{start:c.start??null,end:c.end??null}});
    $("status").textContent=shared?"Playback range saved to the music folder.":"Saved on this device. Connect the music folder in File access settings to share ranges.";
  updateDetails(true);
}
const {updateDetails,setDetailsOpen,refreshInspectorQueue}=createInspector();

function edits(){
  const track=selection.size===1?trackAt(selection.values().next().value):null;
  return [["Undo",()=>historyAction("undo")],["Redo",()=>historyAction("redo")],["Edit…",editMetadata],
  ...(canFixMatch(track)?[["Fix match…",()=>fixMatch(track)]]:[]),
  ["Rename track title",async()=>{const t=await one();await call("title",{id:t.id,value:await ask("Track title",{value:t.title})});warmQueue();await reload();}],
  ["Edit file tags",async()=>{const t=await one();const tags={TITLE:"title",ARTIST:"artistDisplay",ALBUM:"album",ALBUMARTIST:"artist",GENRE:"genre"};
    const key=await ask("File tag",{choices:Object.keys(tags).map(k=>({id:k,name:k}))});
    const value=await ask("Edit "+key.toLowerCase(),{value:t[tags[key]]||""});const editor=await call("metadata",{ids:[t.id]});await saveTrackEdit("saveFileMetadata",editor.id,{[key]:value},"“"+t.title+"”");}],
  ["Edit playback range",editRange],
  ["Rename file",()=>review("rename")],["Organize files by artist",()=>review("organize")],["Delete from library…",()=>review("delete")],
  ...(listId?[["Remove from playlist",removePlaylistSelection]]:[])];}
const eqPresets=["Auto","Flat","Warm","Clarity","Punch"];
async function chooseEq(value){
  await call("setting",{id:"eq",value});
  eqMode=value;await setTone();
}
async function customEq(){
  const original=eqMode, dlg=$("review"),body=$("reviewBody");
  let values=original.startsWith("Custom|")?original.split("|").slice(1).map(Number):[0,0,0];
  const update=()=>{eqMode="Custom|"+values.join("|");if(ctx){values.forEach((v,i)=>filters[i].gain.setTargetAtTime(v,ctx.currentTime,.04));
    preamp.gain.setTargetAtTime(10**(-values.reduce((n,v)=>n+Math.max(v,0),0)/20),ctx.currentTime,.04);}};
  dlg.querySelector("h2").textContent="Custom equalizer";body.replaceChildren();
  ["Bass · 120 Hz","Midrange · 1 kHz","Treble · 6.5 kHz"].forEach((name,i)=>{
    const label=document.createElement("label"),caption=document.createElement("span"),slider=document.createElement("input");
    slider.type="range";slider.min=-6;slider.max=6;slider.step=.5;slider.value=values[i];
    slider.setAttribute("aria-label",name);
    const title=()=>{
      const gain=values[i]+" dB";
      caption.textContent=name+"    "+gain;slider.setAttribute("aria-valuetext",gain);
    };
    title();slider.oninput=()=>{values[i]=Number(slider.value);title();update();};
    label.append(caption,slider);body.append(label);
  });
  $("confirm").textContent="Apply";dlg.showModal();body.querySelector("input").focus();update();
  const apply=await new Promise(resolve=>{const done=value=>{dlg.oncancel=null;dlg.close();resolve(value);};
    $("confirm").onclick=()=>done(true);$("cancel").onclick=()=>done(false);dlg.oncancel=e=>{e.preventDefault();done(false);};});
  $("confirm").textContent="Continue";
  const preview=eqMode;eqMode=original;
  if(apply){
    try{await chooseEq(preview);}
    catch(error){if(eqMode===original)await setTone();throw error;}
  }else await setTone();
  return apply;
}
$("edit").onclick=run(async e=>{
  const anchor=e.currentTarget.getBoundingClientRect(), history=await call("history");
  const actions=["undo","redo"].map(key=>{
    const title=key==="undo"?"Undo":"Redo";
    return [history[key]?title+" "+history[key]:title,history[key]?()=>historyAction(key):null];
  });
  popup([...actions,...edits().slice(2)],anchor.left,anchor.bottom+2);
});
tool("eq",()=>[...eqPresets.map(m=>[(m===eqMode?"✓ ":"")+m,()=>chooseEq(m)]),["Custom…",customEq]]);
let connecting=false;
async function connectToPlex(reason=""){
  if(connecting)return;
  connecting=true;
  setSetupBusy(true);
  try{
    if(reconnecting)await reconnecting;
    const saved=await call("connectionInfo");
    let result;
    if(saved.saved){
      const choice=await ask("Connect to Plex",{connection:true,lines:reason?[reason]:[],choices:[
        {id:"open",name:saved.name?"Open "+saved.name:"Open saved library",remote:saved.remote},
        {id:"change",name:"Change library…"}, {id:"switch",name:"Switch account…"}
      ]});
      if(choice.id==="open"){
        $("status").textContent="Opening your saved Plex library…";
        result=await call("reconnect",{value:choice.remote?"remote":"auto"});
      }else result=await choosePlexLibrary(choice.id==="switch");
    }else result=await choosePlexLibrary(false);
    if(!result)throw Error("The saved library is unavailable.");
    setSource(result);clearCastDevice();await reload(false);
    $("status").textContent=result.warning || "Connected to "+result.libraryTitle+".";
  }catch(error){
    if(error.message!=="Canceled")throw error;
    $("status").textContent="Connection canceled.";
  }finally{
    try{await call("endConnect");}
    finally{connecting=false;setSetupBusy(false);}
  }
}
async function choosePlexLibrary(switchAccount){
  $("status").textContent="Connecting to Plex… Complete sign-in in your browser if prompted.";
  const servers=await call("connect",{value:switchAccount?"fresh":""});
  if(!servers.length)throw Error("This Plex account has no available servers.");
  const server=await ask("Choose your Plex server",{choices:servers,connection:true});
  $("status").textContent="Finding music libraries…";
  const libraries=await call("server",{id:server.id,value:server.remote?"remote":"auto"});
  if(!libraries.length)throw Error("This server has no music libraries available to your account.");
  const id=libraries.length===1?libraries[0].id:await ask("Choose your music library",{choices:libraries});
  $("status").textContent="Loading your music library…";
  return call("library",{id});
}
let importing=false;
async function importMusic(folderOnly=false){
  if(importing)return;
  if(!connected)throw Error("Connect to a Plex music library first.");
  importing=true;$("importMusic").disabled=true;
  try{
    const {instance,roots}=await call("importLocations");
    if(!roots.length)throw Error("Plex didn’t provide any music folders for this library. Check your library access.");
    const id=roots.length===1?roots[0]:await ask("Import into music folder",{choices:roots.map(root=>({id:root,name:root}))});
    const result=await call(folderOnly?"importFolder":"importMusic",{id,extra:instance});
    if(result.canceled)return;
    if(inSongs()&&result.copied)await firstSongs();
    $("status").textContent=result.summary;
    if(result.errors?.length)await ask("Import results",{lines:[result.summary,...result.errors]});
    return result.summary;
  }finally{importing=false;$("importMusic").disabled=!connected;}
}
$("importMusic").onclick=run(()=>importMusic());
const libraryActions=()=>[["Plex connection…",()=>connectToPlex()],["Downloads",()=>openDownloads()],["Download selected tracks",()=>downloadMusic()],["Import music…",()=>importMusic()],["Sync",async()=>{if(!connected)throw Error("Connect to Plex first.");await reload();}],
  ["New playlist",newList]];
const librarySettings=()=>[
  ["Choose import folder…",()=>importMusic(true)],
  ["File access settings…",()=>call("fileAccessSettings")],
];
tool("library",()=>[...libraryActions(),...librarySettings()]);
const textSizes=["85","100","115","130"];
let textSize="100";
function applyTextSize(value){
  textSize=textSizes.includes(value)?value:"100";
  const scale=Number(textSize)/100,root=document.documentElement;
  const firstRow=grid.scrollTop/rowHeight,playerScroll=$("playerScroll");
  const firstPlayerRow=playerScroll.scrollTop/playerRowHeight;
  rowHeight=Math.round(24*scale);playerRowHeight=Math.round(26*scale);headerHeight=Math.round(28*scale);
  root.style.setProperty("--text-scale",String(scale));
  root.style.setProperty("--row-height",rowHeight+"px");
  root.style.setProperty("--header-height",headerHeight+"px");
  root.style.setProperty("--player-row-height",playerRowHeight+"px");
  $("spacer").style.height=rowCount()*rowHeight+"px";grid.scrollTop=firstRow*rowHeight;
  $("playerRows").style.height=playerItems.length*playerRowHeight+"px";
  playerScroll.scrollTop=firstPlayerRow*playerRowHeight;
  render();drawPlayerRows();
}
let startupUpdates=false,checkingUpdates=false;
let generatedTrackCount=50;
const settings=$("settings");
function refreshSettings(){
  const root=document.documentElement;
  $("settingsTheme").value=currentTheme;
  $("settingsAccentRow").hidden=!["Clicktunes","Clicktunes Dark"].includes(currentTheme);
  $("settingsAccent").value=clicktunesAccent.name;
  $("settingsGlassRow").hidden=["Bitstream 98","LimeWireframe"].includes(currentTheme);
  $("settingsGlass").checked=glassWanted;
  $("settingsFont").value=root.dataset.font;
  $("settingsTextSize").value=textSize;
  $("settingsBold").checked=root.classList.contains("boldText");
  $("settingsVisualizer").value=meterStyle;
  const custom=eqMode.startsWith("Custom|");
  $("settingsEq").value=custom?"Custom":eqMode;
  $("settingsEditEq").hidden=!custom;
  $("settingsTrackCount").value=String(generatedTrackCount);
  $("settingsUpdates").value=startupUpdates?"on":"off";
}
function openSettings(){
  refreshSettings();
  $("settingsStatus").textContent="Other than Music Assistant, changes save automatically.";
  settings.showModal();
  $("settingsContent").scrollTop=0;
  loadAssistantSettings();
}
const assistantUrl=$("assistantUrl"),assistantToken=$("assistantToken");
let assistantEnabled=false,assistantRevision=0,savedUrl="";
settings.addEventListener("close",()=>{assistantRevision++;assistantToken.value="";});
function assistantFields(url,status){
  savedUrl=assistantUrl.value=url;
  $("assistantStatus").textContent=status;
  $("assistantForget").hidden=!assistantEnabled;
  assistantUrl.oninput();
}
assistantUrl.oninput=()=>{
  assistantToken.placeholder=savedUrl && assistantUrl.value.trim()===savedUrl?"Leave blank to use saved token":"Paste access token";
};
async function loadAssistantSettings(){
  const revision=++assistantRevision;
  assistantToken.value="";
  assistantFields("",assistantEnabled?"Reading Keychain…":"Disabled");
  if(!assistantEnabled)return;
  try{
    const data=await call("assistantInfo");
    if(revision===assistantRevision && !assistantUrl.value)assistantFields(data.url,data.status);
  }catch(error){if(revision===assistantRevision)$("assistantStatus").textContent=error.message;}
}
for(const action of ["assistantTest","assistantSave","assistantForget"]){
  $(action).onclick=()=>{
    const id=assistantUrl.value.trim(),value=assistantToken.value,revision=++assistantRevision;
    const forget=action==="assistantForget",test=action==="assistantTest";
    return settingsAction(async()=>{
      const count=await call(action,forget?{}:{id,value});
      if(!test){
        assistantEnabled=!forget;
        if(remote)clearCastDevice();
        if(revision===assistantRevision){assistantToken.value="";assistantFields(forget?"":id,forget?"Disabled":"Enabled");}
      }
      return forget?"Music Assistant disabled. Token removed from Keychain.":
        (test?"Connected. ":"Music Assistant enabled. ")+count+" player"+(count===1?"":"s")+" found.";
    },forget?"Removing token…":"Testing connection…");
  };
}
// Serialize writes so quick changes finish in order. Re-read the applied values
// after the last write, including when a request failed or a picker was canceled.
let settingsWrite=Promise.resolve();
async function settingsAction(action,pending="Saving…"){
  settings.setAttribute("aria-busy","true");
  const status=$("settingsStatus");
  status.textContent=pending;
  const write=settingsWrite.then(action).catch(error=>{
    if(error.message==="Canceled")return "";
    if(!settings.open)$("status").textContent=error.message;
    return error.message;
  });
  settingsWrite=write;
  const message=await write;
  if(settingsWrite!==write)return;
  refreshSettings();
  settings.removeAttribute("aria-busy");
  status.textContent=message??"";
}
function configureSettings(){
  function options(id,values){
    for(const value of values)$(id).add(new Option(value,value));
  }
  options("settingsTheme",themes.map(t=>t.name));
  options("settingsAccent",clicktunesAccents.map(a=>a.name));
  for(const [key,label] of Object.entries(fontChoices))$("settingsFont").add(new Option(label,key));
  for(const size of textSizes)$("settingsTextSize").add(new Option(size+"%",size));
  options("settingsVisualizer",visualizerStyles);
  options("settingsEq",eqPresets);
  $("settingsEq").add(new Option("Custom…","Custom"));
  for(const n of [25,50,75,100])$("settingsTrackCount").add(new Option(n+" tracks",String(n)));

  function bind(controlId,id,apply){
    const control=$(controlId);
    control.onchange=()=>{
      const value=control.type==="checkbox"?(control.checked?"on":"off"):control.value;
      return settingsAction(async()=>{
        await call("setting",{id,value});
        apply(value);
        return "Saved.";
      });
    };
  }
  bind("settingsTheme","theme",value=>applyTheme(themes.find(t=>t.name===value)));
  bind("settingsAccent","clicktunesAccent",value=>applyClicktunesAccent(clicktunesAccents.find(a=>a.name===value)));
  bind("settingsGlass","glass",value=>{glassWanted=value==="on";syncGlass();});
  bind("settingsFont","font",applyFont);
  bind("settingsTextSize","textSize",applyTextSize);
  bind("settingsBold","boldText",value=>document.documentElement.classList.toggle("boldText",value==="on"));
  bind("settingsVisualizer","nowPlayingVisualizer",applyMeter);
  bind("settingsTrackCount","generatedTrackCount",value=>{generatedTrackCount=Number(value);});
  bind("settingsUpdates","startupUpdates",value=>{startupUpdates=value==="on";});
  const editEq=()=>settingsAction(async()=>(await customEq())?"Saved.":"","");
  $("settingsEditEq").onclick=editEq;
  $("settingsEq").onchange=()=>{
    const value=$("settingsEq").value;
    if(value==="Custom")return editEq();
    return settingsAction(async()=>{await chooseEq(value);return "Saved.";});
  };
  $("settingsImport").onclick=()=>settingsAction(()=>importMusic(true),"Opening import folder picker…");
  $("settingsFileAccess").onclick=()=>settingsAction(async()=>{await call("fileAccessSettings");},"Opening file access settings…");
  $("settingsDone").onclick=()=>settings.close();
}
async function waitForReview(){
  while(document.querySelector("dialog[open]")){
    const active=document.querySelector("dialog[open]");
    await new Promise(resolve=>active.addEventListener("close",resolve,{once:true}));
  }
}
async function checkUpdates(manual){
  if(checkingUpdates)return;
  checkingUpdates=true;
  let installing=false;
  try{
    const result=await call("checkUpdates");
    if(!result.available){
      if(manual)$("status").textContent="Mixamp "+result.installed+" is up to date.";
      return;
    }
    await waitForReview();
    if(!manual && !startupUpdates)return;
    await ask("Mixamp "+result.latest+" is available",{lines:["Download the update and restart Mixamp to install it?"],confirmLabel:"Install and restart"});
    installing=true;$("status").textContent="Downloading and verifying Mixamp "+result.latest+"…";
    savePlayback(true);await playbackWrite;
    await call("installUpdate",{value:result.latest});
  }catch(error){if((manual || installing) && error.message!=="Canceled")$("status").textContent=(installing?"Update failed. ":"Could not check for updates. ")+error.message;}
  finally{checkingUpdates=false;}
}
function installNativeMenus(){
  const bridge=window.external;
  if(!bridge?.receiveMessage||!bridge?.sendMessage)return;
  const commands=new Map();
  function item(label,action){const id=String(commands.size);commands.set(id,action);return {label,id};}
  function actions(entries){return entries.map(([label,fn])=>item(label,fn));}
  const groups=[
    {label:"Library",children:actions(libraryActions())},
    {label:"Edit",children:actions(edits().filter(([label])=>label!=="Remove from playlist"))},
    {label:"Mixamp",children:[
      item("Settings…",()=>{openSettings();bridge.sendMessage("settings-open");}),
      item("Check for Updates…",()=>checkUpdates(true))
    ]}
  ];
  bridge.receiveMessage(run(async msg=>{
    if(msg==="library-changes"){
      if(connected && inSongs() && selection.size===0)await displaySongPage(0,false,true);
      else $("status").textContent="Library changes found. Reopen Library to refresh this view.";
      return;
    }
    if(msg.startsWith("artist-index:")){
      if(inSongs() && pendingSongs.has(0) && ["artist","artistDisplay"].includes(songSort)){
        const [done,total]=msg.slice("artist-index:".length).split("/");
        artistProgress="Indexing artists · "+Number(done).toLocaleString()+(total?" of "+Number(total).toLocaleString():"")+" tracks";
        updateBrowseActivity();
      }
      return;
    }
    if(msg.startsWith("import-progress:")){$("status").textContent=msg.slice("import-progress:".length);return;}
    if(msg.startsWith("titlebar-height:")){
      titleBarHeight=Number(msg.slice("titlebar-height:".length));
      document.documentElement.style.setProperty("--titlebar-height",titleBarHeight+"px");
      layoutPlaybackGlass();
      return;
    }
    if(msg.startsWith("glass-active:")){
      const root=document.documentElement;
      root.classList.toggle("glass",msg!=="glass-active:off");
      root.classList.toggle("liquid",msg==="glass-active:liquid");
      if(root.classList.contains("liquid"))layoutPlaybackGlass();
      return;
    }
    if(msg==="menus-ready"){
      syncGlass();
      for(const id of ["library","edit","eq"])$(id).hidden=true;
      return;
    }
    if(!msg.startsWith("menu:")||document.querySelector("dialog[open]")||setupBusy)return;
    closePopup();
    const action=commands.get(msg.slice(5));if(action)await action();
  }));
  bridge.sendMessage("menus:"+JSON.stringify(groups));
}
document.onkeydown=run(async e=>{
  if(setupBusy)return;
  if(e.defaultPrevented||document.querySelector("dialog[open]")||!menu.hidden)return;
  const mod=e.metaKey||e.ctrlKey, key=e.key;
  const browsing=section==="Radio"&&!listId;
  const back=(key==="Escape" || e.altKey&&key==="ArrowLeft" || e.metaKey&&key==="[");
  if(back && creditBack){e.preventDefault();await creditBack();return;}
  if(back && (inQueue()&&stationName || browsing&&$("radioPane").querySelector("h2"))){
    e.preventDefault();await browseRadio();return;
  }
  const target=e.target;
  if(key===" "&&!mod&&!e.altKey&&!e.shiftKey&&!e.isComposing &&
      !target.isContentEditable&&!target.closest("input:not([type=range]),textarea")){
    e.preventDefault();
    if(!e.repeat)await toggleAudio();
    return;
  }
  if(target.closest("input:not([type=range]),select,textarea,[contenteditable=true]"))return;
  if((key==="ArrowDown"||key==="ArrowUp")&&!mod && target.matches(".station, aside button")){
    const items=[...document.querySelectorAll(target.matches(".station")?"#radioPane .station":"aside button")].filter(b=>b.offsetHeight);
    e.preventDefault();items[Math.max(0,Math.min(items.length-1,items.indexOf(target)+(key==="ArrowDown"?1:-1)))]?.focus();
    return;
  }
  if(mod && key.toLowerCase()==="f"){
    const search=browsing?$("radioPane").querySelector("input"):$("search");
    if(search){e.preventDefault();search.focus();search.select();}
    return;
  }
  if(mod && ["1","2","3"].includes(key)){
    e.preventDefault();
    if(key==="2")await browseRadio();else{if(key==="1")await openSongs();else show("Up Next",queue);grid.focus();}
    return;
  }
  if(mod && (key==="ArrowLeft"||key==="ArrowRight")){
    e.preventDefault();if(!e.repeat)await advance(key==="ArrowRight"?1:-1);return;
  }
  if(mod && key.toLowerCase()==="z"){e.preventDefault();await historyAction(e.shiftKey?"redo":"undo");return;}
  if(target!==grid || !rowCount())return;
  if((key==="Delete" || key==="Backspace") && !mod && !e.altKey && !e.shiftKey && (listId || localPlaylistId)){
    e.preventDefault();
    if(!e.repeat)await removePlaylistSelection();
    return;
  }
  if(key==="Enter"){e.preventDefault();if(!e.repeat)await startSelection();return;}
  const page=Math.max(1,Math.floor((grid.clientHeight-headerHeight)/rowHeight));
  const positions={ArrowDown:cursor+1,ArrowUp:cursor-1,PageDown:cursor+page,PageUp:cursor-page,Home:0,End:rowCount()-1};
  if(!(key in positions))return;
  e.preventDefault();
  const i=Math.max(0,Math.min(positions[key],rowCount()-1));
  select(i,{shiftKey:e.shiftKey});
  if(i*rowHeight<grid.scrollTop)grid.scrollTop=i*rowHeight;
  else if((i+1)*rowHeight+headerHeight>grid.scrollTop+grid.clientHeight)grid.scrollTop=(i+1)*rowHeight+headerHeight-grid.clientHeight;
});
run(async()=>{const config=await call("config");assistantEnabled=config.assistantEnabled;initializeSources(config);themes=config.themes;glassWanted=config.glass;
  startupUpdates=config.startupUpdates===true;
  if(startupUpdates)void checkUpdates(false);
  generatedTrackCount=config.generatedTrackCount??50;
  configurePaneWidth($("sourcesSplitter"),config,"sidebarWidth",132,1);
  configurePaneWidth($("inspectorSplitter"),config,"detailsWidth",180,-1);
  if(typeof config.columnOrder==="string"){
    const order=config.columnOrder.split("|");
    const rank=([key])=>{const i=order.indexOf(key);return i<0?order.length:i;};
    fields.sort((a,b)=>rank(a)-rank(b));
  }
  if(config.columnWidths){
    try{
      const saved=JSON.parse(config.columnWidths);
      for(const [key] of fields){
        const width=saved?.[key];
        if(Number.isInteger(width) && width>=minColumnWidth && width<=maxColumnWidth)columnWidths[key]=width;
      }
    }catch{/* Use the default layout if a saved layout cannot be read. */}
  }
  clicktunesAccents=config.clicktunesAccents;
  applyClicktunesAccent(clicktunesAccents.find(a=>a.name===config.clicktunesAccent));
  for(const key of Object.keys(wingWidths)){
    const width=Number(config[key]);
    if(Number.isInteger(width) && width>=190 && width<=4096)wingWidths[key]=width;
  }
  visualizerStyles=config.visualizerStyles;meterStyle=config.nowPlayingVisualizer;$("bars").hidden=meterStyle==="Off";
  applyTextSize(config.textSize);applyFont(config.font);document.documentElement.classList.toggle("boldText",config.boldText);eqMode=config.eq;limeStyle=config.limeStyle==="modern"?"modern":"traditional";applyTheme(themes.find(t=>t.name===config.theme));
  if(config.columns){const saved=config.columns.split("|").filter(k=>fields.some(f=>f[0]===k));if(saved.length)columns=new Set(saved);}
  const [key,order]=(config.songSort??"").split("|");
  if(fields.some(f=>f[0]===key) && (order==="1"||order==="-1")){songSort=key;songDirection=Number(order);}
  downloadScope=config.scope;configureSettings();installNativeMenus();show("Songs",[]);restorePlayback(config);await refreshDownloadMarkers();
  let savedSearch;
  try{savedSearch=JSON.parse(config.librarySearch||"null");}catch{/* Older profiles have no saved search. */}
  const savedPage=savedSearch?.credit?.id?savedSearch:null;
  if(savedPage)savedSearch=savedPage.parent;
  if(typeof savedSearch?.query!=="string" || !savedSearch.query.trim() || searchEdits || !inSongs())savedSearch=null;
  if(savedSearch)lastSearchValue=config.librarySearch;
  const launchView=radioView;
  if(savedSearch?.source==="plex"){
    $("search").value=savedSearch.query;$("filter").value=savedSearch.field||"";
  }
  const cached=await call("launchSongs",{id:songSort,extra:String(songDirection)});
  if(cached && inSongs() && !$("search").value){
    exactCount=cached.total!=null || !cached.more;
    if(exactCount)collectionTotal=cached.total??cached.tracks.length;
    songCount=cached.total??cached.tracks.length+(cached.more?1:0);
    songPages.set(0,cached.tracks);
    $("spacer").style.height=rowCount()*rowHeight+"px";
    render();
  }
  connectionMessage="Reconnecting to Plex…";updateBrowseActivity();
  if(config.setupNeeded && !navConfigured && !config.hasLocalMusic)setSetupBusy(true);
  let needsReconnect=false, reason="";
  const restore=new AbortController();
  const timeout=setTimeout(()=>restore.abort(),config.setupNeeded?300000:config.remoteRoute?45000:8000);
  reconnecting=call("resume",{},restore.signal).then(resumed=>{
    setSource(resumed);
    connected=!!resumed && !resumed.needsSignIn;
    $("importMusic").disabled=!connected;updateShuffleButton();updateTotals();updateDetails(true);
    needsReconnect=!connected && (!!cached || !!resumed?.needsSignIn);
  }).catch(error=>{needsReconnect=true;reason=restore.signal.aborted?"Plex is taking longer than expected to reconnect.":error.message;});
  try{await reconnecting;}finally{clearTimeout(timeout);reconnecting=null;connectionMessage="";updateBrowseActivity();setSetupBusy(false);}
  const reopenCredit=savedPage && downloadScope===config.scope && !searchEdits && radioView===launchView &&
    (savedPage.credit.local?config.hasLocalMusic:isNav(savedPage.credit)?navConfigured:connected);
  if(savedSearch && !searchEdits && radioView===launchView && downloadScope===config.scope){
    const {source,query,field,firstRow}=savedSearch;
    if(source==="plex" && connected || source==="local" && config.hasLocalMusic || source==="nav" && navConfigured){
      restoringSearch=true;
      try{
        const view=radioView+(source==="plex"?0:1);
        if(source==="local")await openLocal();
        if(source==="nav")await openNav();
        if(view!==radioView || searchEdits)return;
        $("search").value=query;$("filter").value=field||"";
        if(source==="plex")await updateSongSearch();
        else{
          sort=savedSearch.sort||"";direction=savedSearch.direction===-1?-1:1;refreshView();
        }
        if(view===radioView && !searchEdits && Number.isFinite(firstRow) && firstRow>0){
          if(ranged() && !exactCount && firstRow>=rowCount())await songPage(Math.floor(firstRow/songPageSize)*songPageSize);
          if(view===radioView && !searchEdits){grid.scrollTop=firstRow*rowHeight;render();}
        }
        if(connected && $("folders").open)await loadLists();
        if(reopenCredit && view===radioView && !searchEdits)await openCredit(savedPage.credit,returnToPage(),savedPage);
        return;
      }finally{restoringSearch=false;}
    }
  }
  restoringSearch=false;
  if(reopenCredit){
    const credit=savedPage.credit;
    await openCredit(credit,credit.local?()=>openLocal():isNav(credit)?()=>openNav():openSongs,savedPage);
    return;
  }
  if(config.hasPlex && !connected)$("plexState").textContent="Offline";
  if(navConfigured){
    if(!connected && inSongs() && !config.hasLocalMusic && !config.hasDownloads){await openNav();return;}
    void refreshNavStations().catch(()=>{});
    if(needsReconnect && !inSongs())return;
  }
  if(!connected && config.hasLocalMusic && inSongs()){await openLocal();return;}
  if(!config.hasPlex && !navConfigured && !config.hasLocalMusic && inSongs()){show("Up Next",queue);return;}
  if(needsReconnect && config.hasDownloads){
    if(inSongs())await openDownloads();
    $("status").textContent="Plex is offline. Downloaded music is available.";
    return;
  }
  if(needsReconnect && (localPage || creditPage?.local))return;
  if(needsReconnect && config.hasLocalMusic){await openLocal();return;}
  if(needsReconnect && navConfigured)return;
  if(needsReconnect){await waitForReview();await connectToPlex(reason||"Sign in to reopen your saved library.");return;}
  if(connected && inSongs()){
    const cachedSelection=[...selection].map(i=>[i,trackAt(i)?.id]);
    const generation=songRequest;
    render();
    if($("search").value.trim())await updateSongSearch();
    else await displaySongPage(0,false,true);
    if(generation===songRequest){
      for(const [i,id] of cachedSelection)if(id && trackAt(i)?.id!==id)selection.delete(i);
      render();
    }
  }
  if(connected && $("folders").open)await loadLists();
})();
