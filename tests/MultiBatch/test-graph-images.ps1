param([Parameter(Mandatory)][string]$KernelSource)
$ErrorActionPreference='Stop'
$source=Get-Content -Raw -LiteralPath (Join-Path $KernelSource 'src/CoopBots.Kernel/Vendor/ReferenceHotKernel/Search/HotExecutionGraph.cs')
$start=$source.IndexOf('[ThreadStatic] private static byte[]? lookupBuffer')
$end=$source.IndexOf('private void Save(', $start)
if($start -lt 0 -or $end -le $start){throw 'Cannot locate snapshot storage'}
$edgeStart=$source.IndexOf('private struct Edge')
$edgeEnd=$source.IndexOf('private readonly EdgePool pool=', $edgeStart)
$code=@"
#nullable enable
using System;
using System.Collections.Generic;
public class ImageTest {
    $($source.Substring($start,$end-$start))
    private struct HotHash128 {}
    private struct HotChoiceSelection {}
    private class HotColdSidecar {}
#pragma warning disable CS0649
    $($source.Substring($edgeStart,$edgeEnd-$edgeStart))
#pragma warning restore CS0649
    public void Check(){
        var pool=new EdgePool();
        var edgeIds=new int[8192];
        var alive=new HashSet<int>();
        var random=new Random(99);
        for(int pass=0;pass<30;pass++){
            for(int i=0;i<edgeIds.Length;i++){
                if(edgeIds[i]!=0)continue;
                int id=pool.Add(new Edge{Id=i+1,Cold=new HotColdSidecar()});
                if(!alive.Add(id) || id>8192)throw new Exception("edge reuse");
                edgeIds[i]=id;
            }
            for(int i=0;i<edgeIds.Length;i++){
                int j=(i*211)%edgeIds.Length;
                int id=edgeIds[j];
                if(pool.At(id).Id!=j+1)throw new Exception("edge content");
                if(pass%3==0 || random.Next(2)==0){
                    alive.Remove(id);
                    pool.Release(id);
                    edgeIds[j]=0;
                }
            }
        }
        byte[] mutable=new byte[2048];
        var first=SharePacked(mutable);
        if(first!=SharePacked(mutable))throw new Exception("reuse");
        ReleaseImage(first);
        mutable[120]=1;
        var second=SharePacked(mutable);
        if(DecodeImage(first)[120]!=0 || DecodeImage(second,true)[120]!=1)throw new Exception("mutable alias");
        ReleaseImage(second);
        var a=StoreImage(EncodeImage(mutable),7);
        var a2=StoreImage(EncodeImage(mutable),7);
        mutable[120]=2;
        var b=StoreImage(EncodeImage(mutable),7);
        if(a==b || a2!=a)throw new Exception("collision");
        ReleaseImage(a);
        if(DecodeImage(a2)[120]!=1)throw new Exception("premature eviction");
        var read=DecodeImage(a2);
        ReleaseImage(a2);
        if(images[7]!=b)throw new Exception("evicted wrong owner");
        mutable[120]=3;
        var c=StoreImage(EncodeImage(mutable),7);
        if(a!=c || read[120]!=1 || DecodeImage(c,true)[120]!=3)throw new Exception("slot reuse");
        ReleaseImage(b);
        ReleaseImage(c);
        ReleaseImage(first);
        if(pages.Exists(page=>page!=null))throw new Exception("page leak");
        first=SharePacked(new byte[2048]);
        Random rng=new Random(71);
        for(int i=0;i<261;i++){
            int size=i switch {258=>1128,259=>2067,260=>16000,_=>i};
            byte[] data=new byte[size];
            for(int kind=0;kind<4;kind++){
                if(kind==1)Array.Fill(data,(byte)255);
                if(kind==2)rng.NextBytes(data);
                if(kind==3)for(int j=0;j<size;j++)if(rng.Next(20)!=0)data[j]=0;
                var id=SharePacked(data); var child=DecodeImage(id); ReleaseImage(id);
                var parent=DecodeImage(first,true);
                if(parent[120]!=0 || !child.SequenceEqual(data))throw new Exception("roundtrip "+size);
            }
        }
        ReleaseImage(first);
        var ids=new ImageId[4096];
        byte[] input=new byte[128];
        for(int pass=0;pass<3;pass++){
            for(int i=0;i<ids.Length;i++){
                BitConverter.TryWriteBytes(input.AsSpan(),i+pass);
                ids[i]=SharePacked(input);
            }
            for(int i=0;i<ids.Length;i++){
                int j=(i*211)%ids.Length;
                if(BitConverter.ToInt32(DecodeImage(ids[j]))!=j+pass)throw new Exception("wrong state");
                ReleaseImage(ids[j]);
            }
            if(pages.Exists(page=>page!=null)||recycled.Count!=pages.Count||
                Array.Exists(images,id=>id.Page!=0))throw new Exception("leaked page/cache");
        }
        if(pages.Count!=4)throw new Exception("page IDs not recycled");
        // A live neighbour keeps the page while the other slot churns.
        var anchor=SharePacked(new byte[128]);
        for(int i=0;i<1000;i++)ReleaseImage(SharePacked(input));
        long start=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<10000;i++)ReleaseImage(SharePacked(input));
        long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        Console.WriteLine("10k slot reuses: "+bytes+" allocated bytes");
        if(bytes>1024)throw new Exception("per-slot allocation");
        ReleaseImage(anchor);
    }
}
"@
Add-Type $code
[ImageTest]::new().Check()
'Graph storage: copy, reuse, mutation, collision, eviction, size passed'
