using System.Security.Cryptography;
using System.Text;

namespace HammerMcp.Core.Playtest;

public sealed record PlaytestPreferenceFile(string Name, byte[]? Original);
public sealed record PlaytestPreferenceSnapshot(string GameDirectory,IReadOnlyList<PlaytestPreferenceFile> Files);
public sealed record PlaytestPreferenceRestore(string[] Restored,string[] Removed);

/// <summary>Capture three known engine preferences; restore only a matched, exclusively opened post-game state.</summary>
public static class PlaytestPreferences
{
    private static readonly string[] Names=["config.cfg","video.txt","video.bak"];
    public static PlaytestPreferenceSnapshot Snapshot(string gameDirectory)
    {
        PlaytestRuns.RequireSafePath(gameDirectory);
        string root=Path.GetFullPath(gameDirectory);
        return new(root,Names.Select(name=>new PlaytestPreferenceFile(name,Read(FilePath(root,name)))).ToArray());
    }
    public static string Token(PlaytestPreferenceSnapshot snapshot)
    {
        Check(snapshot);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach(var file in snapshot.Files)
        {
            hash.AppendData(Encoding.ASCII.GetBytes(file.Name+"\0"));
            var data=Read(FilePath(snapshot.GameDirectory,file.Name));
            hash.AppendData([data is null?(byte)0:(byte)1]);
            if(data is not null)hash.AppendData(SHA256.HashData(data));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    public static PlaytestPreferenceRestore Restore(PlaytestPreferenceSnapshot snapshot,string expectedCurrentToken)
    {
        Check(snapshot);
        var locks=new Dictionary<string,FileStream?>();
        var current=new Dictionary<string,byte[]?>();
        try
        {
            foreach(var file in snapshot.Files)
            {
                string path=FilePath(snapshot.GameDirectory,file.Name);
                if(File.Exists(path))
                {
                    var stream=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                    locks.Add(file.Name,stream);
                    if(stream.Length>1_048_576)throw new IOException("A preference grew beyond the restoration budget.");
                    var bytes=new byte[checked((int)stream.Length)];stream.ReadExactly(bytes);current[file.Name]=bytes;
                }
                else {locks.Add(file.Name,null);current[file.Name]=null;}
            }
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach(var file in snapshot.Files)
            {
                hash.AppendData(Encoding.ASCII.GetBytes(file.Name+"\0"));
                var bytes=current[file.Name];hash.AppendData([bytes is null?(byte)0:(byte)1]);
                if(bytes is not null)hash.AppendData(SHA256.HashData(bytes));
            }
            if(Convert.ToHexString(hash.GetHashAndReset())!=expectedCurrentToken)throw new IOException("Preferences changed after inspection; no restoration was performed.");
            var restored=new List<string>();var removed=new List<string>();
            foreach(var file in snapshot.Files)
            {
                var data=current[file.Name];
                if((data is null && file.Original is null)||(data is not null && file.Original is not null && data.AsSpan().SequenceEqual(file.Original)))continue;
                string path=FilePath(snapshot.GameDirectory,file.Name);
                if(file.Original is { } original)
                {
                    if(locks[file.Name] is { } stream) {stream.Position=0;stream.Write(original);stream.SetLength(original.Length);stream.Flush(true);}
                    else {using var created=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);created.Write(original);created.Flush(true);}
                    restored.Add(file.Name);
                }
                else
                {
                    // Closing this exclusive handle is necessary before deleting on Windows.
                    locks[file.Name]?.Dispose();locks[file.Name]=null;
                    if(!File.Exists(path)||!File.ReadAllBytes(path).AsSpan().SequenceEqual(data!))throw new IOException("A preference changed before its removal.");
                    File.Delete(path);removed.Add(file.Name);
                }
            }
            return new(restored.ToArray(),removed.ToArray());
        }
        finally{foreach(var stream in locks.Values)stream?.Dispose();}
    }
    private static byte[]? Read(string path)
    {
        if(!File.Exists(path))return null;
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>1_048_576)throw new InvalidDataException("Preference exceeds the 1 MiB snapshot budget.");
        var data=new byte[checked((int)stream.Length)];stream.ReadExactly(data);return data;
    }
    private static string FilePath(string root,string name)
    {string path=Path.Combine(root,"cfg",name);PlaytestRuns.RequireSafePath(path);return path;}
    private static void Check(PlaytestPreferenceSnapshot snapshot)
    {
        if(!snapshot.Files.Select(f=>f.Name).SequenceEqual(Names))throw new ArgumentException("Unexpected engine preference snapshot.");
        PlaytestRuns.RequireSafePath(snapshot.GameDirectory);
    }
}
