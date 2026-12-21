"use strict";

function configurePaneWidth(splitter,config,id,minimum,direction){
  const pane=$(splitter.getAttribute("aria-controls")),library=$("trackLibrary");
  const saved=Number(config[id]),maximum=720;
  let preferred="",drag=null,writer=Promise.resolve();
  function apply(value){
    preferred=value;
    if(value==="")pane.style.removeProperty("--pane-width");
    else pane.style.setProperty("--pane-width",value+"px");
  }
  function save(){
    const value=String(preferred);
    writer=writer.then(run(()=>call("setting",{id,value})));
  }
  if(Number.isInteger(saved) && saved>=minimum)apply(Math.min(saved,maximum));

  // Only take space from the library, leaving the opposite pane and gutters intact.
  function bounds(){
    const zoom=splitter.currentCSSZoom||1;
    const width=pane.getBoundingClientRect().width/zoom;
    const room=width+library.getBoundingClientRect().width/zoom-222;
    const max=Math.max(minimum,Math.min(maximum,Math.floor(room)));
    return {width:Math.min(Math.round(width),max),max,zoom};
  }
  const observer=new ResizeObserver(()=>{
    if(!splitter.getClientRects().length)return;
    const {width,max}=bounds();
    splitter.setAttribute("aria-valuemin",minimum);
    splitter.setAttribute("aria-valuemax",max);
    splitter.setAttribute("aria-valuenow",width);
    splitter.setAttribute("aria-valuetext",width+" pixels");
  });
  observer.observe(pane);observer.observe(library);
  splitter.onpointerdown=e=>{
    if(e.button!==0 || !e.isPrimary || drag)return;
    e.preventDefault();
    splitter.focus({preventScroll:true});
    drag={id:e.pointerId,x:e.clientX,...bounds(),preferred};
    splitter.setPointerCapture(e.pointerId);
  };
  // WebKit can otherwise start a native image/row drag as the divider moves.
  document.addEventListener("dragstart",e=>{
    if(drag){e.preventDefault();e.stopPropagation();}
  },true);
  splitter.onpointermove=e=>{
    if(e.pointerId!==drag?.id)return;
    const delta=direction*(e.clientX-drag.x)/drag.zoom;
    const next=Math.max(minimum,Math.min(drag.max,Math.round(drag.width+delta)));
    apply(next===drag.width?drag.preferred:next);
  };
  splitter.onpointercancel=()=>{
    if(drag)apply(drag.preferred);
    drag=null;
  };
  splitter.onlostpointercapture=()=>{
    if(drag && preferred!==drag.preferred)save();
    drag=null;
  };
  function reset(){apply("");save();}
  splitter.ondblclick=reset;
  splitter.onkeydown=e=>{
    if(e.altKey || e.ctrlKey || e.metaKey || drag)return;
    if(e.key==="Enter"){e.preventDefault();if(!e.repeat)reset();return;}
    const {width,max}=bounds(),step=direction*(e.shiftKey?1:16);
    const value={ArrowLeft:width-step,ArrowRight:width+step,Home:minimum,End:max}[e.key];
    if(value==null)return;
    e.preventDefault();
    const next=Math.max(minimum,Math.min(max,value));
    if(next!==width){apply(next);save();}
  };
}

function createInspector(){
  const pane=$("inspector"),tabs=[...pane.querySelectorAll('[role="tab"]')];
  const favorite=$("detailFavorite"),more=$("detailMore"),art=$("detailArt");
  const refreshInspectorQueue=createInspectorQueue();
  let tab=tabs[0],current=null;

  function setDetailsOpen(open){
    pane.hidden=!open;
    $("inspectorSplitter").hidden=!open;
    $("inspect").setAttribute("aria-expanded",String(open));
    updateDetails();
    if(open)tab.focus({preventScroll:true});
    else if(!$("inspect").hidden)$("inspect").focus({preventScroll:true});
  }
  $("inspect").onclick=()=>setDetailsOpen(pane.hidden);
  $("collapseInspector").onclick=()=>setDetailsOpen(false);
  pane.onkeydown=e=>{
    if(e.key==="Escape"){e.preventDefault();setDetailsOpen(false);}
  };
  for(const button of tabs){
    button.onclick=()=>{
      tab=button;
      for(const item of tabs){
        const selected=item===tab;
        item.setAttribute("aria-selected",String(selected));
        item.tabIndex=selected?0:-1;
        $(item.getAttribute("aria-controls")).hidden=!selected;
      }
      tab.focus({preventScroll:true});updateDetails();
    };
    button.onkeydown=e=>{
      if(e.metaKey || e.ctrlKey || e.altKey)return;
      const i=tabs.indexOf(button),n=tabs.length;
      const index={ArrowLeft:(i+n-1)%n,ArrowRight:(i+1)%n,Home:0,End:n-1}[e.key];
      if(index!=null){e.preventDefault();tabs[index].click();}
    };
  }

  function updateDetails(force=false){
    const selected=!grid.hidden && selection.size===1?trackAt(selection.values().next().value):null;
    const track=pane.hidden?null:selected??nowPlayingTrack()??null;
    if(force || (current?.track??null)!==track){
      current?.request.abort();
      if(popupTrigger===more)closePopup();
      current=track?{track,request:new AbortController(),params:{id:track.id,extra:track.offlineScope||""}}:null;
      art.hidden=true;art.removeAttribute("src");
      $("detailContent").hidden=!track;$("detailPrompt").hidden=!!track;
      $("lyricsTitle").textContent=track?.title||"";
      $("lyricsArtist").textContent=track?.artistDisplay||"";
      $("lyricsText").textContent="";
      $("lyricsMessage").textContent=track?"":"Select or play a track to see its lyrics.";
      $("detailsPanel").scrollTop=$("lyricsPanel").scrollTop=0;
    }
    if(tab===$("queueTab"))refreshInspectorQueue(false);
    if(!current)return;
    if(tab===$("detailsTab") && !current.details){
      current.details=true;
      showDetails(current);
    }
    if(tab===$("lyricsTab") && !current.lyrics){
      current.lyrics=true;
      void showLyrics(current);
    }
  }

  async function showLyrics(view){
    const message=$("lyricsMessage");
    message.textContent="Loading lyrics…";
    try{
      const words=view.track.id && !view.track.navStation?await call("lyrics",view.params,view.request.signal):"";
      if(view!==current)return;
      $("lyricsText").textContent=words?.trim()||"";
      message.textContent=$("lyricsText").textContent?"":"No lyrics available.";
    }catch(error){
      if(view===current)message.textContent="Couldn’t load lyrics. "+error.message;
    }
  }

  function facts(id,entries){
    const list=$(id);list.replaceChildren();
    for(const [label,value] of entries){
      if(value==null || value==="" || value===false)continue;
      const term=document.createElement("dt"),description=document.createElement("dd");
      term.textContent=label;description.textContent=value;list.append(term,description);
    }
  }
  function bytes(size){
    let unit=0;
    while(size>=1000 && unit<4){size/=1000;unit++;}
    return size.toLocaleString(undefined,{maximumFractionDigits:1})+" "+["B","KB","MB","GB","TB"][unit];
  }
  function showFacts(view){
    const t=view.fresh||view.track,parts=t.parts||[];
    facts("detailFacts",[["Year",t.year||""],["Genre",t.genre]]);
    facts("detailAudio",[["Format",t.format?.toUpperCase()],["Bitrate",t.bitrate?t.bitrate+" kbps":""],
      ["Duration",t.duration>0?time(t.duration/1000):t.length!=="0:00" && t.length]]);
    const added=t.addedAt==null?null:new Date(t.addedAt*1000);
    const plays=view.info?.plays??(t.playCount>0?t.playCount:null);
    facts("detailStats",[["Plays",plays?.toLocaleString()],["Date added",added && Number.isFinite(+added) && addedDateFormat.format(added)]]);
    const path=parts.map(p=>p.file).filter(Boolean).join("\n");
    $("detailPath").textContent=path;
    $("detailPath").parentElement.hidden=!path;
    const size=parts.length && parts.every(p=>p.size>0)?bytes(parts.reduce((sum,p)=>sum+p.size,0)):"";
    facts("fileFacts",[["Size",size],["Server",view.info?.server]]);
    $("detailFile").hidden=!path && !$("fileFacts").childElementCount;
  }
  function showArt(view,url){
    if(!url)return;
    art.onload=()=>{if(view===current && art.naturalWidth)art.hidden=false;};
    art.src=url;
  }
  function showFavorite(on){
    favorite.setAttribute("aria-pressed",String(on));
    favorite.title=on?"Remove from favorites":"Add to favorites";
  }
  function onlinePlex(t){return connected && !t.offlineScope && !isLocal(t) && !isNav(t);}
  function showDetails(view){
    const t=view.track,signal=view.request.signal;
    $("detailTitle").textContent=t.title;
    creditText($("detailArtist"),t,"artistDisplay",t.artistDisplay);
    creditText($("detailAlbum"),t,"album",t.album);
    $("detailMessage").textContent="";
    $("detailRange").hidden=true;
    $("detailAdd").disabled=!t.id;
    favorite.disabled=true;showFavorite(false);
    showFacts(view);
    if(!t.id && t===nowPlayingTrack())showArt(view,remote?.artwork);
    if(!t.id || t.navStation)return;
    if(isNav(t) && t.thumb)showArt(view,navMedia("cover",t.thumb));
    call("inspectorInfo",view.params,signal).then(info=>{
      if(view!==current)return;
      view.info=info;showFavorite(info.favorite);favorite.disabled=false;
      showFacts(view);
      if(isLocal(t) || t.offlineScope)showArt(view,info.artwork);
    }).catch(error=>{if(view===current)$("detailMessage").textContent=error.message;});
    if(!onlinePlex(t))return;
    call("trackDetails",{id:t.id},signal).then(data=>{
      if(view!==current)return;
      view.fresh=data.track;
      if(data.track)creditText($("detailAlbum"),data.track,"album",data.track.album);
      showFacts(view);showArt(view,data.artwork);
      const duration=data.track?.duration||t.duration;
      if(duration>0 && data.range)editCue(view,duration,data.range);
    }).catch(error=>{if(view===current)$("detailMessage").textContent=error.message;});
  }
  favorite.onclick=run(async()=>{
    const view=current,value=favorite.getAttribute("aria-pressed")==="true"?"off":"on";
    favorite.disabled=true;
    try{
      const saved=await call("favorite",{...view.params,value});
      if(view===current)showFavorite(saved);
    }finally{if(view===current)favorite.disabled=false;}
  });
  $("detailAdd").onclick=run(()=>addQueue([current.track]));
  async function copy(value,message){
    if(navigator.clipboard?.writeText)await navigator.clipboard.writeText(value);
    else{
      const input=document.createElement("textarea"),focused=document.activeElement;
      input.value=value;input.style.position="fixed";input.style.opacity="0";
      document.body.append(input);input.select();
      try{if(!document.execCommand("copy"))throw Error("Couldn’t copy to the clipboard.");}
      finally{input.remove();focused?.focus({preventScroll:true});}
    }
    $("status").textContent=message;
  }
  $("copyPath").onclick=run(()=>copy($("detailPath").textContent,"File path copied."));
  more.onclick=()=>{
    const track=current.fresh||current.track,album=creditFor(track,"album"),rect=more.getBoundingClientRect();
    const items=[["Copy title",()=>copy(track.title,"Title copied.")]];
    if(album)items.push(["Open album",()=>openCredit(album)]);
    if(isLocal(track))items.push(["Add to local playlist…",()=>addLocalSelection([track])]);
    if(track.id && onlinePlex(track))items.push(["Add to playlist…",()=>addList([track])],["Edit…",()=>editMetadata([track])]);
    const selected=current.track;
    if(canFixMatch(selected))items.push(["Fix match…",()=>fixMatch(selected)]);
    popup(items,rect.left,rect.bottom+2,more);
  };
  menu.addEventListener("keydown",e=>{
    if(popupTrigger!==more)return;
    if(e.key==="Tab"){closePopup(true);return;}
    const items=[...menu.children],i=items.indexOf(document.activeElement),n=items.length;
    const index={ArrowUp:(i+n-1)%n,ArrowDown:(i+1)%n,Home:0,End:n-1}[e.key];
    if(index!=null){e.preventDefault();items[index].focus();}
  });

  function editCue(view,duration,range){
    const rail=$("cueRail"),start=$("cueStart"),end=$("cueEnd"),save=$("cueSave"),reset=$("cueReset");
    const stamp=ms=>time(ms/1000)+(ms%1000?"."+String(ms%1000).padStart(3,"0"):"");
    let from=range.start??0,to=range.end??duration,drag=null;
    let expectedCue={start:range.start??null,end:range.end??null};
    start.max=end.max=duration;start.value=from;end.value=to;
    function paint(){
      const a=start.valueAsNumber,b=end.valueAsNumber;
      rail.style.setProperty("--from",100*a/duration+"%");
      rail.style.setProperty("--to",100*b/duration+"%");
      start.setAttribute("aria-valuetext",$("cueFrom").textContent=stamp(a));
      end.setAttribute("aria-valuetext",$("cueTo").textContent=stamp(b));
      start.setAttribute("aria-valuemax",b-1);end.setAttribute("aria-valuemin",a+1);
      reset.disabled=a===0 && b===duration;
      save.disabled=a===from && b===to;
    }
    function move(input,value){
      input.value=input===start?Math.min(value,end.valueAsNumber-1):Math.max(value,start.valueAsNumber+1);
      paint();
    }
    for(const input of [start,end]){
      input.oninput=()=>move(input,input.valueAsNumber);
      input.onkeydown=e=>{
        const step=e.shiftKey?100:1000;
        const delta={ArrowLeft:-step,ArrowDown:-step,ArrowRight:step,ArrowUp:step,PageUp:10000,PageDown:-10000,Home:-duration,End:duration}[e.key];
        if(delta!=null){e.preventDefault();move(input,input.valueAsNumber+delta);}
      };
    }
    // Each slider leaves one thumb's width for the other, even for a 1 ms clip.
    function position(e,input){
      const rect=rail.getBoundingClientRect(),radius=parseFloat(getComputedStyle(rail).getPropertyValue("--radius"));
      const inset=input===start?radius:input===end?3*radius:2*radius;
      return Math.round(duration*(e.clientX-rect.left-inset)/(rect.width-4*radius));
    }
    rail.onpointerdown=e=>{
      if(e.button!==0 || start.disabled || !e.isPrimary)return;
      e.preventDefault();rail.setPointerCapture(e.pointerId);
      const ms=position(e);
      drag=ms<(start.valueAsNumber+end.valueAsNumber)/2?start:end;
      drag.focus({preventScroll:true});move(drag,position(e,drag));
    };
    rail.onpointermove=e=>{if(drag && rail.hasPointerCapture(e.pointerId))move(drag,position(e,drag));};
    rail.onlostpointercapture=()=>{drag=null;};
    reset.onclick=()=>{start.value=0;end.value=duration;paint();(save.disabled?start:save).focus();};
    save.onclick=run(async()=>{
      const a=start.valueAsNumber,b=end.valueAsNumber;
      start.disabled=end.disabled=save.disabled=reset.disabled=true;
      try{
        const {shared}=await call("cue",{id:view.track.id,value:a===0?"":stamp(a),extra:b===duration?"":stamp(b),expectedCue});
        if(view!==current)return;
        expectedCue={start:a===0?null:a,end:b===duration?null:b};
        from=a;to=b;$("status").textContent=shared?"Playback range saved to the music folder.":"Saved on this device. Connect the music folder in File access settings to share ranges.";
      }finally{
        if(view===current){start.disabled=end.disabled=false;paint();}
      }
    });
    start.disabled=end.disabled=false;paint();$("detailRange").hidden=false;
  }
  return {updateDetails,setDetailsOpen,refreshInspectorQueue};
}

// Window long queues just like the main grid, keeping keyboard focus on the list.
function createInspectorQueue(){
  const panel=$("queuePanel"),list=$("inspectorQueue"),rows=$("inspectorQueueRows");
  let tracks=null,at=-1,cursor=0,count=0,height=0;
  function draw(){
    if(!count || !list.clientHeight)return;
    const first=Math.max(0,Math.floor(list.scrollTop/height)-2);
    const last=Math.min(count,first+Math.ceil(list.clientHeight/height)+5);
    const fragment=document.createDocumentFragment();
    for(let i=first;i<last;i++){
      const song=tracks[i],item=document.createElement("div");
      item.id="inspectorTrack"+i;item.dataset.index=i;item.setAttribute("role","option");
      item.style.top=i*height+"px";item.style.height=height+"px";
      item.setAttribute("aria-posinset",i+1);item.setAttribute("aria-setsize",count);
      item.setAttribute("aria-selected",String(i===cursor));
      if(i===at)item.setAttribute("aria-current","true");
      item.title=[song.title,song.artistDisplay].filter(Boolean).join(" · ");
      for(const [tag,value] of [["span",i===at?"▶":i+1],["strong",song.title],["small",song.artistDisplay],["time",song.length]]){
        const cell=document.createElement(tag);cell.textContent=value||"";item.append(cell);
      }
      fragment.append(item);
    }
    rows.replaceChildren(fragment);
    if(cursor>=first && cursor<last)list.setAttribute("aria-activedescendant","inspectorTrack"+cursor);
    else list.removeAttribute("aria-activedescendant");
  }
  function reveal(index){
    cursor=Math.max(0,Math.min(count-1,index));
    const y=cursor*height;
    if(y<list.scrollTop || y+height>list.scrollTop+list.clientHeight)list.scrollTop=y;
    draw();
  }
  list.onscroll=draw;
  new ResizeObserver(draw).observe(list);
  list.onclick=run(e=>{
    const item=e.target.closest('[role="option"]');
    if(item){list.focus();reveal(Number(item.dataset.index));return playQueueTrack(cursor);}
  });
  list.onkeydown=run(e=>{
    if(e.metaKey || e.ctrlKey || e.altKey)return;
    if(e.key==="Enter"){e.preventDefault();if(!e.repeat)return playQueueTrack(cursor);return;}
    const page=Math.max(1,Math.floor(list.clientHeight/height));
    const index={ArrowDown:cursor+1,ArrowUp:cursor-1,Home:0,End:count-1,PageUp:cursor-page,PageDown:cursor+page}[e.key];
    if(index!=null){e.preventDefault();reveal(index);}
  });
  return function refreshInspectorQueue(force=true){
    if(panel.hidden || $("inspector").hidden)return;
    const items=castDevice?castTracks:queue,index=castDevice?castIndex:queueAt;
    const follow=items!==tracks || index!==at;
    if(!force && !follow && count===items.length && height===playerRowHeight*2)return;
    tracks=items;at=index;count=items.length;height=playerRowHeight*2;
    $("queueMessage").hidden=!!count;list.hidden=!count;
    rows.style.height=count*height+"px";
    if(!count){rows.replaceChildren();list.removeAttribute("aria-activedescendant");return;}
    if(follow)reveal(at);else draw();
  };
}
