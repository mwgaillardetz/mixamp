using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Mixamp.Core;

public static class TagEditor
{
    static readonly Dictionary<string, (string Id3, string Mp4)> Fields = new()
    {
        ["TITLE"] = ("TIT2", "©nam"),
        ["ARTIST"] = ("TPE1", "©ART"),
        ["ALBUMARTIST"] = ("TPE2", "aART"),
        ["ALBUM"] = ("TALB", "©alb"),
        ["GENRE"] = ("TCON", "©gen"),
        ["DATE"] = ("TDRC", "©day"),
        ["DISCNUMBER"] = ("TPOS", "disk"),
        ["TRACKNUMBER"] = ("TRCK", "trkn"),
    };

    public static bool Supported(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".flac" or ".mp3" or ".m4a";

    // Plex can serve an MP3 starting at its first MPEG frame. Always edit the
    // shared copy so its ID3 frames, including artwork, survive that response.
    public static async Task<string> VerifyStagedOriginal(Plex api, Part part, string staged, string? approvedDigest=null)
    {
        using var local = File.OpenRead(staged);
        if (local.Length != part.Size) throw new IOException($"The size of {part.File} changed. Sync and reopen Edit.");
        var original = await SHA256.HashDataAsync(local);
        if(approvedDigest!=null && Convert.ToHexString(original)!=approvedDigest)
            throw new IOException("The file changed after preview. Review the match again.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var response = await api.OpenAudio(part.Key, null, deadline.Token);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new IOException("Plex did not return the complete media part.");
        await using var content = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        while (true)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            int read = await content.ReadAsync(buffer,deadline.Token);
            if (read == 0) break;
            digest.AppendData(buffer,0,read);
        }
        var fromPlex = digest.GetHashAndReset();
        if (original.AsSpan().SequenceEqual(fromPlex)) return Convert.ToHexString(original);

        if (Path.GetExtension(part.File).Equals(".mp3", StringComparison.OrdinalIgnoreCase) && local.Length >= 10)
        {
            byte[] header = new byte[10];
            local.Position = 0;
            local.ReadExactly(header);
            if (header.AsSpan(0,3).SequenceEqual("ID3"u8) && header[3] is 3 or 4 && header[5] == 0)
            {
                long offset = 10L + SyncSize(header.AsSpan(6));
                if (offset + 4 <= local.Length)
                {
                    local.Position = offset;
                    if (local.ReadByte() == 0xff && (local.ReadByte() & 0xe0) == 0xe0)
                    {
                        local.Position = offset;
                        var withoutId3 = await SHA256.HashDataAsync(local);
                        if (withoutId3.AsSpan().SequenceEqual(fromPlex)) return Convert.ToHexString(original);
                    }
                }
            }
        }
        throw new IOException($"The shared file does not match the media Plex served for {part.File}. Check the music folder in File access settings, then sync and reopen Edit.");
    }

    public static void EditCopy(string path, Dictionary<string, string> edits)
    {
        if (!Supported(path) || edits.Keys.Any(k => !Fields.ContainsKey(k)))
            throw new IOException("This file or field is read-only.");
        if (Path.GetExtension(path).Equals(".flac", StringComparison.OrdinalIgnoreCase))
        {
            FlacGuard.EditCopy(path, edits);
            return;
        }
        string Signature() =>
            Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                ? Mp3(path, edits)
                : Mp4(path, edits);
        string before = Signature();
        uint trackTotal,
            discTotal;
        using (var file = TagLib.File.Create(path))
        {
            var tag = file.Tag;
            trackTotal = tag.TrackCount;
            discTotal = tag.DiscCount;
            foreach (var (k, v) in edits)
            {
                string[] list = v == "" ? [] : [v];
                uint Number() =>
                    v == "" ? 0
                    : uint.TryParse(v, out var n) ? n
                    : throw new IOException("Enter a whole number.");
                switch (k)
                {
                    case "TITLE":
                        tag.Title = v;
                        break;
                    case "ALBUM":
                        tag.Album = v;
                        break;
                    case "ARTIST":
                        tag.Performers = list;
                        break;
                    case "ALBUMARTIST":
                        tag.AlbumArtists = list;
                        break;
                    case "GENRE":
                        tag.Genres = list;
                        break;
                    case "DATE":
                        tag.Year = Number();
                        break;
                    case "DISCNUMBER":
                        tag.Disc = Number();
                        break;
                    case "TRACKNUMBER":
                        tag.Track = Number();
                        break;
                }
            }
            if (Path.GetExtension(path).Equals(".mp3",StringComparison.OrdinalIgnoreCase))
                WriteMp3Frames(file,edits);
            else
            {
                if ((file.TagTypesOnDisk & TagLib.TagTypes.Id3v1) == 0)
                    file.RemoveTags(TagLib.TagTypes.Id3v1);
                file.Save();
            }
        }
        if (before != Signature())
            throw new IOException(
                "This tag variant changed unrelated metadata or encoded audio. The original was retained."
            );
        using var check = TagLib.File.Create(path);
        var t = check.Tag;
        if (t.TrackCount != trackTotal || t.DiscCount != discTotal)
            throw new IOException("Track or disc total changed.");
        foreach (var (k, v) in edits)
        {
            string? actual = k switch
            {
                "TITLE" => t.Title,
                "ALBUM" => t.Album,
                "ARTIST" => string.Join("\0", t.Performers),
                "ALBUMARTIST" => string.Join("\0", t.AlbumArtists),
                "GENRE" => string.Join("\0", t.Genres),
                "DATE" => t.Year == 0 ? "" : t.Year.ToString(),
                "DISCNUMBER" => t.Disc == 0 ? "" : t.Disc.ToString(),
                _ => t.Track == 0 ? "" : t.Track.ToString(),
            };
            if ((actual ?? "") != v)
                throw new IOException("Tag verification failed for " + k);
        }
    }

    // Saving an entire ID3 tag can normalize unrelated frames (including artwork).
    // Replace only requested frames on the staged copy, retaining every other
    // frame byte-for-byte and reusing the existing tag's padding.
    static void WriteMp3Frames(TagLib.File file, Dictionary<string,string> edits)
    {
        file.Seek(0);
        var header = file.ReadBlock(10);
        var version = header[3];
        int oldSize = SyncSize(header.Data.AsSpan(6));
        var original = file.ReadBlock(oldSize);
        if (original.Count != oldSize) throw new IOException("Truncated ID3 tag.");
        var frames = new TagLib.ByteVector();
        var changed = edits.Keys.Select(k => Fields[k].Id3).ToHashSet();
        // ID3v2.3 stores the year in TYER; v2.4 uses TDRC. Both are
        // considered part of a DATE edit for replacement and signature checks.
        if (edits.ContainsKey("DATE"))
        {
            changed.Add("TYER");
            changed.Add("TDRC");
            if (edits["DATE"] != "")
            {
                string id = version == 3 ? "TYER" : "TDRC";
                byte[] text = version == 3
                    ? Encoding.Latin1.GetBytes(edits["DATE"])
                    : Encoding.UTF8.GetBytes(edits["DATE"]);
                byte[] data = new byte[text.Length + 1];
                data[0] = version == 3 ? (byte)0 : (byte)3;
                text.CopyTo(data, 1);
                byte[] frameHeader = new byte[10];
                Encoding.ASCII.GetBytes(id, frameHeader);
                if (version == 3)
                    BinaryPrimitives.WriteInt32BigEndian(frameHeader.AsSpan(4), data.Length);
                else
                    TagLib.Id3v2.SynchData.FromUInt((uint)data.Length).CopyTo(frameHeader, 4);
                frames.Add(new TagLib.ByteVector(frameHeader));
                frames.Add(new TagLib.ByteVector(data));
            }
        }
        var tag = (TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2);
        foreach (var frame in tag.GetFrames())
        {
            string id = frame.FrameId.ToString();
            if (!changed.Contains(id)) continue;
            if (edits.ContainsKey("DATE") && id is ("TYER" or "TDRC")) continue;
            frames.Add(frame.Render(version));
        }
        for (int offset = 0; offset + 10 <= oldSize && original[offset] != 0;)
        {
            var id = original.Mid(offset,4).ToString();
            var length = original.Mid(offset+4,4).Data;
            int size = version == 4 ? SyncSize(length) : BinaryPrimitives.ReadInt32BigEndian(length);
            if (size < 0 || size > oldSize-offset-10) throw new IOException("Invalid ID3 frame length.");
            if (!changed.Contains(id)) frames.Add(original.Mid(offset,size+10));
            offset += size+10;
        }
        if (frames.Count < oldSize) frames.Add(new TagLib.ByteVector(oldSize-frames.Count));
        if (frames.Count > 0x0fffffff) throw new IOException("The edited ID3 tag is too large.");
        var replacement = header.Mid(0,6);
        replacement.Add(TagLib.Id3v2.SynchData.FromUInt((uint)frames.Count));
        replacement.Add(frames);
        file.Insert(replacement,0,oldSize+10);
    }

    static int SyncSize(ReadOnlySpan<byte> bytes)
    {
        int n = 0;
        foreach (var b in bytes)
        {
            if (b > 127)
                throw new IOException("Invalid ID3 size.");
            n = (n << 7) | b;
        }
        return n;
    }

    static string Mp3(string path, Dictionary<string, string> edits)
    {
        using var f = File.OpenRead(path);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] header = new byte[10];
        f.ReadExactly(header);
        if (
            !header.AsSpan(0, 3).SequenceEqual("ID3"u8)
            || header[3] is not (3 or 4)
            || header[5] != 0
        )
            throw new IOException("Only ordinary ID3v2.3 and v2.4 headers are writable.");
        h.AppendData(header.AsSpan(0, 6));
        int version = header[3];
        long end = 10L + SyncSize(header.AsSpan(6));
        if (end > f.Length)
            throw new IOException("Truncated ID3 tag.");
        var omit = edits.Keys.Select(k => Fields[k].Id3).ToHashSet();
        if (omit.Contains("TDRC"))
            omit.Add("TYER");
        while (f.Position + 10 <= end)
        {
            f.ReadExactly(header);
            if (header[0] == 0)
                break;
            int size =
                version == 4
                    ? SyncSize(header.AsSpan(4, 4))
                    : BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
            if (size < 0 || size > end - f.Position || header[8] != 0 || header[9] != 0)
                throw new IOException("Read-only ID3 frame variant.");
            if (omit.Contains(Encoding.ASCII.GetString(header, 0, 4)))
                f.Position += size;
            else if (header[0] == 'T' && size is > 0 and <= 1048576)
            {
                byte[] text = new byte[size];
                f.ReadExactly(text);
                int length = size;
                if (text[0] is 0 or 3 && size > 1 && text[^1] == 0)
                    length--;
                h.AppendData(header.AsSpan(0, 4));
                h.AppendData(BitConverter.GetBytes(length));
                h.AppendData(text.AsSpan(0, length));
            }
            else
            {
                h.AppendData(header);
                HashBytes(f, h, size);
            }
        }
        f.Position = end;
        HashBytes(f, h, f.Length - end);
        return Convert.ToHexString(h.GetHashAndReset());
    }

    static void HashBytes(Stream s, IncrementalHash hash, long size)
    {
        var buffer = new byte[(int)Math.Min(size, 65536)];
        while (size > 0)
        {
            int n = (int)Math.Min(buffer.Length, size);
            s.ReadExactly(buffer, 0, n);
            hash.AppendData(buffer, 0, n);
            size -= n;
        }
    }

    static string Mp4(string path, Dictionary<string, string> edits)
    {
        using var f = File.OpenRead(path);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var omit = edits.Keys.Select(k => Fields[k].Mp4).ToHashSet();
        bool metadata = false;
        List<(long Start,long End)> media=[];
        List<(long Position,long End,int Width)> offsets=[];
        void Walk(long stop, string parent, int depth)
        {
            if (depth > 12)
                throw new IOException("Unsupported MP4 nesting.");
            byte[] head = new byte[8];
            while (f.Position < stop)
            {
                long begin = f.Position;
                f.ReadExactly(head);
                long size = BinaryPrimitives.ReadUInt32BigEndian(head);
                string type = Encoding.Latin1.GetString(head, 4, 4);
                if (size == 1)
                {
                    f.ReadExactly(head);
                    size = BinaryPrimitives.ReadInt64BigEndian(head);
                }
                if (size == 0)
                    size = stop - begin;
                long end = checked(begin + size);
                if (end < f.Position || end > stop)
                    throw new IOException("Invalid MP4 atom size.");
                if (type is "free" or "skip" || parent == "ilst" && omit.Contains(type))
                {
                    f.Position = end;
                    continue;
                }
                h.AppendData(Encoding.Latin1.GetBytes(type));
                if (parent == "meta" && type == "hdlr")
                {
                    if (end - f.Position is < 24 or > 4096)
                        throw new IOException("Unknown metadata handler.");
                    byte[] handler = new byte[end - f.Position];
                    f.ReadExactly(handler);
                    if (!handler.AsSpan(8, 4).SequenceEqual("mdir"u8))
                        throw new IOException("Unknown metadata handler.");
                    h.AppendData(handler.AsSpan(0, 12));
                    continue;
                }
                if (
                    type
                    is "moov"
                        or "udta"
                        or "meta"
                        or "ilst"
                        or "trak"
                        or "mdia"
                        or "minf"
                        or "stbl"
                )
                {
                    if (type == "meta")
                        HashBytes(f, h, 4);
                    if (type == "ilst")
                        metadata = true;
                    Walk(end, type, depth + 1);
                }
                else
                {
                    if (type == "mdat" && depth == 0) media.Add((f.Position,end));
                    h.AppendData(BitConverter.GetBytes(end - f.Position));
                    if (parent=="stbl" && type is "stco" or "co64")
                    {
                        offsets.Add((f.Position,end,type=="stco" ? 4 : 8));
                        f.Position=end;
                        continue;
                    }
                    HashBytes(f, h, end - f.Position);
                }
            }
        }
        Walk(f.Length, "", 0);
        if (!metadata || media.Count==0)
            throw new IOException("Unsupported MP4 metadata layout.");
        // In a fast-start M4A, enlarging moov shifts the entire mdat. The
        // absolute chunk offsets MUST move too. Verify the exact byte within
        // the same media atom, in addition to hashing all encoded bytes above.
        Span<byte> row=stackalloc byte[8];
        foreach(var (position,end,width) in offsets)
        {
            f.Position=position;
            f.ReadExactly(row);
            long count=BinaryPrimitives.ReadUInt32BigEndian(row[4..]);
            if(BinaryPrimitives.ReadUInt32BigEndian(row)!=0 || end-f.Position!=count*width)
                throw new IOException("Invalid M4A chunk table.");
            h.AppendData(row);
            for(long i=0;i<count;i++)
            {
                f.ReadExactly(row[..width]);
                long offset=width==4 ? BinaryPrimitives.ReadUInt32BigEndian(row) : BinaryPrimitives.ReadInt64BigEndian(row);
                int index=media.BinarySearch((offset,long.MaxValue));
                if(index<0)index=~index-1;
                if(index<0 || offset>=media[index].End)throw new IOException("An M4A chunk points outside the audio data.");
                BinaryPrimitives.WriteInt32BigEndian(row,index);
                h.AppendData(row[..4]);
                BinaryPrimitives.WriteInt64BigEndian(row,offset-media[index].Start);
                h.AppendData(row);
            }
        }
        return Convert.ToHexString(h.GetHashAndReset());
    }
}
