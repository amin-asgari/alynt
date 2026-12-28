using System.Runtime.InteropServices;
using Alynt.Desktop.Services;
using Alynt.Desktop.Networking;
if (!VideoCodec.Available()) throw new Exception("Unavailable");
using var encoder = new VideoCodec(true, 1280,720);
var bytes = new byte[1280*720*4];
for(int i=1;i<bytes.Length;i+=4)bytes[i]=230;
var pin = GCHandle.Alloc(bytes,GCHandleType.Pinned);
var preview = new byte[640*360*4];
var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var sink = new UnityCaptureSink();
await using var receiver = new CameraReceiver(sink, decoder => {
    decoder.RenderTo(preview,640,360,false);
    if(preview[1]<205 || preview[3]!=255)throw new Exception("green preview failed");
},()=>complete.TrySetResult(false));
int requests=0;
receiver.RequestSync=()=>Interlocked.Increment(ref requests);
var assembler = new MediaFrameAssembler();
for(int n=1;n<=10;n++){
    if(n==6)encoder.RequestSync();
    var packet=encoder.Encode(pin.AddrOfPinnedObject(),1280*4,out var key);
    if(packet==null || n==4)continue;
    var frame = new MediaFrame(MediaMessageKind.CameraAvc,packet,n,Flags:(ushort)(key?8:0));
    foreach(var part in MediaProtocol.Encode(frame).Reverse())
        if(MediaProtocol.TryDecode(part,out var fragment) && assembler.TryAccept(fragment,out var parsed))receiver.Submit(parsed);
    await Task.Delay(45);
}
pin.Free();
await Task.Delay(120);
Console.WriteLine($"preview green={preview[1]}, Unity frames={sink.count}, key requests={requests}");
if(complete.Task.IsCompleted || sink.count<6 || requests==0) throw new Exception("Bridge failed");
namespace Alynt.Desktop.Services {
internal class UnityCaptureSink {
    public int count;
    public bool IsConsumerActive => true;
    public bool TryWriteRgba(byte[] data,int length) {
        if(length!=1920*1080*4 || data[1]<205 || data[3]!=255)throw new Exception("Bad unity output");
        count++;
        return true;
    }
}
}
