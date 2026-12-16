function canFixMatch(track){
  return !!matchLibrary && /^\d+$/.test(track?.id) && connected && !track.offlineScope && !track.navStation && !isLocal(track) && !isNav(track);
}

function fixMatch(track){
  if(!canFixMatch(track) || $("fixMatch").open)return;
  if(trackOperationBusy){$("editNotice").hidden=false;$("editActivity").open=true;return;}
  const dialog=$("fixMatch"),body=$("matchBody"),heading=$("matchHeading"),results=$("matchResults");
  const form=$("matchSearch"),artist=$("matchArtist"),title=$("matchTitle"),album=$("matchAlbum");
  const back=$("matchBack"),cancel=$("matchCancel"),next=$("matchNext"),status=$("matchStatus"),error=$("matchError");
  const controller=new AbortController(),library=matchLibrary;
  const active=()=>!controller.signal.aborted&&dialog.open&&cancel.onclick===close&&library===matchLibrary;
  let token,release,slots,rows,preview,releases=[],busy=false,applying=false,notifyPlex=true;
  const join=(...parts)=>parts.filter(Boolean).join(" · ");
  const credit=t=>join(t.title,t.artistDisplay||t.artist,t.album);
  const edition=r=>join(r.artist,r.year,r.detail,r.source);
  const slot=s=>`Disc ${s.disc} · Track ${s.number}`;
  function node(tag,text,cls){
    const el=document.createElement(tag);
    if(text!=null)el.textContent=text;
    if(cls)el.className=cls;
    return el;
  }
  function pair(name,detail){
    const box=node("span",null,"matchPair");
    box.append(node("strong",name),node("span",detail));
    return box;
  }
  function close(){
    if(applying)return;
    controller.abort();dialog.close();
    if(menu.contains(document.activeElement)||document.activeElement===document.body)grid.focus();
  }
  function loading(message){
    busy=!!message;
    status.textContent=message;
    body.inert=busy;
    body.setAttribute("aria-busy",String(busy));
    back.disabled=next.disabled=busy;
    cancel.disabled=applying;
    dialog.classList.toggle("matchBusy",busy);
  }
  async function request(action,fields,message,draw){
    if(busy)return;
    const trigger=document.activeElement;
    error.textContent="";loading(message);
    try{
      const data=await call(action,{id:token,...fields},controller.signal);
      if(!active())return;
      loading("");draw(data);
    }catch(e){
      if(!active())return;
      loading("");error.textContent=e.message;
      trigger?.focus();
    }
  }
  function page(step,label,previous,action,proceed){
    $("matchStep").textContent=step?`${step} / 4`:"";
    heading.textContent=label;
    form.hidden=step!==1;
    results.replaceChildren();
    if(step>1)results.append(pair(release.title,edition(release)));
    delete dialog.dataset.step;
    if(step)dialog.dataset.step=step;
    error.textContent="";
    back.hidden=!previous;back.onclick=previous||null;
    next.hidden=!action;next.textContent=action||"";next.onclick=proceed||null;
    heading.focus();body.scrollTop=0;
  }
  function searchPage(){
    page(1,"Find the right release");
    artist.focus();
    if(releases.length)listReleases();
  }
  function search(local){
    const value=artist.value.trim(),extra=title.value.trim(),searchField=album.value.trim();
    if(!value&&!extra&&!searchField){artist.focus();error.textContent="Enter an artist, track title or release.";return;}
    const source=local?"Plex":"MusicBrainz";
    request(local?"matchSearch":"matchMusicBrainz",{value,extra,searchField},`Searching ${source}…`,data=>{
      results.replaceChildren();
      releases=data;
      if(!data.length){
        status.textContent="No releases found.";
        results.append(node("p",`No results in ${source}. Try a shorter title or a different artist.`));
        artist.focus();return;
      }
      listReleases();
      results.querySelector("button").focus();
    });
  }
  function listReleases(){
    status.textContent=releases.length===1?"1 release":`${releases.length} releases`;
    results.append(node("h3","Choose a release"));
    const list=node("div",null,"matchList");
    for(const r of releases){
      const button=node("button",null,"matchRelease");
      button.append(pair(r.title,edition(r)),node("span","›","matchArrow"));
      button.onclick=()=>request("matchSongs",{value:r.key},"Loading tracks…",data=>{
        release=r;slots=data;songPage();
      });
      list.append(button);
    }
    results.append(list);
  }
  function songPage(){
    page(2,"Choose the track on this release",searchPage);
    if(!slots.songs.length){results.append(node("p","No tracks available. Choose a different release."));return;}
    results.append(node("p","Check the disc, track number and duration. Suggestions may be wrong."));
    const list=node("div",null,"matchList");
    slots.songs.forEach((s,index)=>{
      const button=node("button",null,"matchSong");
      button.append(node("span",slot(s),"matchSlot"),pair(s.title,s.artist));
      if(index===slots.suggested){
        button.classList.add("matchSuggested");
        button.append(node("strong","Likely match","matchBadge"));
      }
      if(s.duration>0)button.append(node("span",time(s.duration/1000),"matchDuration"));
      button.onclick=()=>request("matchChoose",{offset:index},"Checking other Plex tracks…",data=>{
        rows=data;candidatePage(new Set([rows[0].track.id]));
      });
      list.append(button);
    });
    results.append(list);
    list.querySelector(".matchSuggested")?.scrollIntoView({block:"nearest"});
  }
  function candidatePage(selected){
    page(3,rows.length>1?"Fix other tracks from this release?":"Check the selected track",songPage,
      "Preview changes",()=>review(selected,false));
    results.append(node("p",rows.length>1?"These are possible matches in Plex. Select only the tracks you recognize.":"No other likely matches were found in Plex."));
    const list=node("div",null,"matchList");
    const count=()=>status.textContent=`${selected.size} selected`;
    rows.forEach(({track:t,song:s},index)=>{
      const label=node("label",null,"matchCandidate"),input=node("input");
      input.type="checkbox";input.disabled=index===0;input.checked=selected.has(t.id);
      input.onchange=()=>{if(input.checked)selected.add(t.id);else selected.delete(t.id);count();};
      label.append(input,pair(credit(t),`→ ${join(slot(s),s.title,s.artist)}`));
      if(!index)label.append(node("strong","Required","matchBadge"));
      list.append(label);
    });
    results.append(list);count();
  }
  function changes({track:t,song,destination,tags}){
    const original={TITLE:t.title,ARTIST:t.artistDisplay||t.performer,ALBUM:t.album,ALBUMARTIST:t.albumArtistDisplay||t.artist,
      DATE:t.year,YEAR:t.year,DISCNUMBER:t.disc,TRACKNUMBER:t.number,GENRE:t.genre};
    const labels={TITLE:"Title",ARTIST:"Track artist",ALBUM:"Album",ALBUMARTIST:"Album artist",DATE:"Year",YEAR:"Year",
      DISCNUMBER:"Disc",TRACKNUMBER:"Track",GENRE:"Genre"};
    const table=node("table");
    table.append(node("caption",join(slot(song),song.title)));
    const header=table.insertRow();
    for(const value of ["Tag","Current in Plex","New value"])header.append(node("th",value));
    for(const [key,value] of Object.entries(tags)){
      const row=table.insertRow(),before=String(original[key]||"—"),after=String(value||"—");
      row.append(node("th",labels[key]||key),node("td",before),node("td",after));
      if(before!==after)row.className="matchChange";
    }
    const paths=node("dl");
    paths.append(node("dt","Current server path"),node("dd",t.parts[0].file),node("dt","New server path"),node("dd",destination));
    results.append(table,paths);
  }
  function review(selected,verify){
    const message=verify?"Connecting to the music folder and checking files…":"Checking file access, tags and paths…";
    request(verify?"matchVerify":"matchPreview",{ids:[...selected]},message,data=>{
      preview=data;previewPage(selected);
    });
  }
  function previewPage(selected){
    const count=preview.items.length;
    const moves=preview.items.filter(item=>item.track.parts[0].file!==item.destination).length;
    const action=preview.token?(moves?"Apply changes and move files":"Apply tag changes"):preview.accessAction||"Check files…";
    page(4,"Review changes",()=>candidatePage(selected),action,event=>{
      // Preview, Check and Apply share a button. Require a separate click for each.
      if(event.detail>1||busy||trackOperationBusy)return;
      if(preview.token)saveOrCheck(false);
      else review(selected,true);
    });
    const files=n=>n===1?"1 file":`${n} files`;
    if(preview.token){
      const organize=moves?` and move ${files(moves)} to the paths shown`:"";
      results.append(node("p",`Checked ${files(count)}. Mixamp will update only the tags shown for the selected files${organize}. You can’t cancel once this starts.`));
      const option=node("label",null,"matchNotify"),input=node("input");
      input.type="checkbox";input.checked=notifyPlex;
      input.onchange=()=>{notifyPlex=input.checked;};
      option.append(input,pair("Ask Plex to update affected folders","Only the affected albums or tracks, not the whole library."));
      results.append(option);
    }else{
      results.append(node("p",preview.accessHint||"Connect to your music folder to check the selected files."));
      results.append(node("p","Checking won’t change your files."));
    }
    preview.items.forEach(changes);
  }
  async function refreshResult(result){
    if(!result.updated||!Object.keys(result.updated).length)return result.message;
    try{
      await refreshEditedTracks(false,result.updated);
      if(active())updateDetails(true);
      return result.message;
    }catch(e){return result.message+"\nCouldn’t update the track list. "+e.message;}
  }
  async function saveOrCheck(checkOnly){
    if(!active()||busy||trackOperationBusy)return;
    trackOperationBusy=true;applying=!checkOnly;
    const start=checkOnly?"Checking Plex…":"Writing tags and organizing files…";
    error.textContent="";loading(start);heading.focus();
    if(!checkOnly)beginTrackReport(start);
    let result,summary,watch=false;
    try{
      result=checkOnly?await call("matchStatus",{id:token},controller.signal)
        :await call("matchApply",{id:preview.token,value:notifyPlex?"":"defer"});
      if(!active())return;
      watch=!checkOnly&&notifyPlex&&result.watch&&!result.partial&&!result.confirmed&&result.pending!==false;
      summary=watch?result.message:await refreshResult(result);
    }catch(e){
      if(!active())return;
      if(checkOnly){error.textContent=e.message;return;}
      summary=e.message;
      if(e.offline||e instanceof TypeError||e instanceof SyntaxError)summary+=" Mixamp couldn’t verify whether the changes were saved.";
    }finally{
      applying=trackOperationBusy=false;
      if(active()){
        loading("");
        if(checkOnly&&!result)next.focus();
      }
    }
    if(!active())return;
    showResult(result,summary,start,watch);
    if(!watch)return;
    summary=await refreshResult(result);
    if(!active())return;
    try{
      const checked=await call("matchWatch",{id:token},controller.signal);
      if(!active())return;
      const message=await refreshResult(checked);
      if(active())showResult(checked,message,"Checking Plex…");
    }catch(e){
      if(active())showResult(result,summary+"\nAutomatic check failed. "+e.message,start);
    }
  }
  function showResult(result,summary,start,watch=false){
    const pending=result&&!result.partial&&!result.confirmed&&result.pending!==false;
    const label=!result?"Couldn’t complete the match":result.partial?"Some files saved":
      pending?"Files saved and verified":"Match confirmed by Plex";
    showEditActivity(summary,[start,summary]);
    if(!result||result.partial)$("editActivity").open=true;
    page(0,label,null,pending&&!watch?"Check Plex again":null,event=>{
      if(pending&&!watch&&event.detail<=1)saveOrCheck(true);
    });
    status.textContent=watch?"Checking Plex automatically…":pending?"Awaiting Plex confirmation":"";
    if(watch)results.append(node("p","Mixamp checks Plex while this window is open without starting another scan. You can close it at any time.","matchNote"));
    results.append(node("p",summary,"matchSummary"));
    if(pending&&!watch)results.append(node("p","Checking Plex again won’t edit files or start a scan.","matchNote"));
    cancel.textContent="Done";cancel.focus();
  }
  dialog.oncancel=e=>{e.preventDefault();close();};
  dialog.onclose=()=>{if(!dialog.open)controller.abort();};
  cancel.onclick=close;cancel.textContent="Cancel";
  form.onsubmit=e=>{e.preventDefault();search(true);};
  $("matchMusicBrainz").onclick=()=>search(false);
  form.oninput=()=>{releases=[];results.replaceChildren();status.textContent=error.textContent="";};
  $("matchOriginal").textContent=credit(track);
  loading("");page(0,"Checking the selected track");
  dialog.showModal();
  request("matchOpen",{id:track.id,extra:matchLibrary,value:track.parts?.[0]?.file||""},"Reading Plex metadata…",data=>{
    token=data.token;
    $("matchOriginal").textContent=credit(data.track);
    artist.value=data.artist;title.value=data.title;album.value="";
    searchPage();search(true);
  });
}
