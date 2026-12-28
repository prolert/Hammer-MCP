using System.Security.Cryptography;

namespace HammerMcp.Core.Playtest;

public sealed record PlaytestArchivedArtifact(string Role,string SourcePath,string? ArchivePath,string? Sha256,
    long Bytes,bool Removed,string Status);

/// <summary>Archive exact run-owned files before deleting matching originals. Call only after the owned game has exited.</summary>
public static class PlaytestRunArtifacts
{
    private const int LogBudget=16*1024*1024,ImageBudget=8*1024*1024;
    public static PlaytestArchivedArtifact[] ArchiveAndRemove(PlaytestRunPlan plan,string archiveDirectory,string? expectedImageSha256)
    {
        if(plan.RunId.Length!=32||plan.RunId.Any(c=>!char.IsAsciiHexDigit(c))||plan.MapName!="hmcp_"+plan.RunId||
            plan.LogName!=plan.MapName+".log"||plan.ScreenshotName!=plan.MapName+".jpg")
            throw new InvalidDataException("Artifact cleanup requires canonical names from the owned run.");
        string game=Path.GetFullPath(plan.GameDirectory),archive=Path.GetFullPath(archiveDirectory);
        PlaytestRuns.RequireSafePath(game);PlaytestRuns.RequireSafePath(archive);
        if(archive.StartsWith(game+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||string.Equals(game,archive,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The evidence archive must be outside the game directory.");
        Directory.CreateDirectory(archive);
        return [Archive("console",Path.Combine(game,plan.LogName),LogBudget,null),
            Archive("screenshot",Path.Combine(game,"screenshots",plan.ScreenshotName),ImageBudget,expectedImageSha256)];

        PlaytestArchivedArtifact Archive(string role,string source,int budget,string? expectedHash)
        {
            string? destination=null,hash=null;long length=0;
            try
            {
                PlaytestRuns.RequireSafePath(source);
                if(!File.Exists(source))return new(role,source,null,null,0,false,"missing");
                if(role=="screenshot"&&expectedHash is null)return new(role,source,null,null,new FileInfo(source).Length,false,"retained-unverified-image");
                byte[] original;
                DateTime created,written;
                using(var file=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    length=file.Length;
                    if(length>budget)return new(role,source,null,null,length,false,"retained-over-budget");
                    var info=new FileInfo(source);created=info.CreationTimeUtc;written=info.LastWriteTimeUtc;
                    original=new byte[checked((int)length)];file.ReadExactly(original);
                    hash=Convert.ToHexString(SHA256.HashData(original));
                    if(expectedHash is not null&&!hash.Equals(expectedHash,StringComparison.OrdinalIgnoreCase))
                        return new(role,source,null,hash,length,false,"retained-changed-image");
                    destination=Path.Combine(archive,"original-"+Path.GetFileName(source));
                    PlaytestRuns.RequireSafePath(destination);
                    if(File.Exists(destination))
                    {
                        if(PlaytestRuns.HashFile(destination)!=hash)return new(role,source,destination,hash,length,false,"retained-archive-conflict");
                    }
                    else
                    {
                        using var saved=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                        saved.Write(original);saved.Flush(true);
                    }
                }
                // Recheck the complete file identity and both hashes after the archive has reached disk.
                PlaytestRuns.RequireSafePath(source);PlaytestRuns.RequireSafePath(destination);
                var current=new FileInfo(source);
                if(!current.Exists||current.Length!=length||current.CreationTimeUtc!=created||current.LastWriteTimeUtc!=written||
                    PlaytestRuns.HashFile(source)!=hash||PlaytestRuns.HashFile(destination)!=hash)
                    return new(role,source,destination,hash,length,false,"retained-changed-after-archive");
                File.Delete(source);
                return new(role,source,destination,hash,length,true,"archived-removed");
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {return new(role,source,destination,hash,length,false,"retained-"+e.GetType().Name);}
        }
    }
}
