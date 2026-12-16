// The playback cursor owns its browse parameters so navigating elsewhere does not interrupt Next.
class PlaybackRange {
  constructor(key, count, exact, pages, read, close) {
    Object.assign(this,{key,count,exact,read,close});
    this.pages=new Map(pages);
    this.positions=new WeakMap();
    this.deleted=new Set();
    this.cursor=0;
    this.order=null;
  }
  async page(offset) {
    if(this.pages.has(offset))return this.pages.get(offset);
    const result=await this.read(offset);
    const rows=result.tracks;
    if(result.total!=null || !result.more){
      this.count=result.total ?? offset+rows.length;
      this.exact=true;
    }else this.count=Math.max(this.count,offset+rows.length+1);
    if(this.pages.size>=5)this.pages.delete(this.pages.keys().next().value);
    this.pages.set(offset,rows);
    return rows;
  }
  async shuffleOrder(makeOrder,current) {
    while(!this.exact)await this.page(Math.floor((this.count-1)/128)*128);
    if(!this.count)throw Error("No tracks to shuffle.");
    const order=await makeOrder(this.count);
    return order.filter(i=>i!==current);
  }
  sequential(current) {
    this.order=null;
    this.cursor=current+1;
  }
  // Read through a page boundary without advancing Next or appending to Up Next.
  async peek(count,cursor=this.cursor,order=this.order) {
    const tracks=[];
    while(tracks.length<count && cursor<(order?.length ?? this.count)){
      const index=order?order[cursor]:cursor, offset=index-index%128;
      const rows=await this.page(offset), track=rows[index-offset];
      if(!track && !order)break;
      if(track?.id && !this.deleted.has(track.id))tracks.push(track);
      cursor++;
    }
    return tracks;
  }
  async nextBatch() {
    const tracks=[];
    while(this.cursor<(this.order?.length ?? this.count) && !tracks.length){
      const index=this.order?this.order[this.cursor]:this.cursor;
      const offset=index-index%128;
      const rows=await this.page(offset);
      if(index-offset>=rows.length){
        if(this.order){this.cursor++;continue;}
        break;
      }
      const end=this.order?index+1:offset+rows.length;
      for(let i=index;i<end;i++){
        const track=rows[i-offset];
        if(track.id && !this.deleted.has(track.id)){this.positions.set(track,i);tracks.push(track);}
        this.cursor++;
      }
    }
    return tracks;
  }
}
