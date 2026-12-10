using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using Wire=CoopBots.Kernel.ReferenceHot.SearchProcessWire;

namespace CoopSolver;

internal static class SearchWorkerProtocol
{
    private const int MaxMessageBytes=32*1024*1024;

    internal static Wire.Message? Receive(Stream stream)
    {
        Span<byte> header=stackalloc byte[4];
        int read=stream.Read(header);
        if(read==0)return null;
        stream.ReadExactly(header[read..]);
        int bytes=BinaryPrimitives.ReadInt32LittleEndian(header);
        if(bytes<=0 || bytes>MaxMessageBytes)throw new InvalidDataException("Invalid search worker frame");
        var payload=new byte[bytes];
        stream.ReadExactly(payload);
        return JsonSerializer.Deserialize<Wire.Message>(payload,Wire.Json)??throw new InvalidDataException("Empty search worker frame");
    }

    internal static void Send(Stream stream,Wire.Message message)
    {
        byte[] payload=JsonSerializer.SerializeToUtf8Bytes(message,Wire.Json);
        if(payload.Length>MaxMessageBytes)throw new InvalidDataException("Search worker frame exceeds its size limit");
        Span<byte> header=stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header,payload.Length);
        stream.Write(header);
        stream.Write(payload);
        stream.Flush();
    }
}
