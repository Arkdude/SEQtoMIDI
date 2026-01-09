using System.Buffers.Binary;
using System.Text;
using NAudio.Midi;

//Naudio: Copyright 2020 Mark Heath

//Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

//The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

namespace SEQtoMIDI_2
{
    internal static class Program
    {
        private const int TicksPerQuarterNote = 384;
        private const int PayloadLength = 4;
        private const int MusicTracks = 2;

        public static int Main()
        {
            foreach (string Filename in Directory.GetFiles(Directory.GetCurrentDirectory()))
            {
                if (Filename.EndsWith(".SEQ", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(Filename);

                        bytes = ApplyRiffWorkaround(bytes);

                        var root = RiffParser.ParseRoot(bytes);
                        var trackPayloads = ExtractTrkcPayloads(root).ToList();

                        if (trackPayloads.Count == 0)
                            throw new InvalidOperationException("Did not find any tracks in the SEQ file.");

                        var midi = new MidiEventCollection(1, TicksPerQuarterNote);
                        int midiTrackIndex = 0;

                        foreach (var payload in trackPayloads)
                        {
                            if (payload.Length < PayloadLength)
                                continue;

                            if ((payload.Length / 4) == 0)
                                continue;

                            if (payload[0] > MusicTracks)
                                continue;

                            var events = BuildMidiEventsFromTrackPayload(payload);

                            if (events.Count == 0)
                                continue;

                            while (midi.Tracks <= midiTrackIndex)
                                midi.AddTrack();

                            foreach (var e in events.OrderBy(e => e.AbsoluteTime).ThenBy(e => EventSortKey(e)))
                                midi.AddEvent(e, midiTrackIndex);

                            midi.AddEvent(new MetaEvent(MetaEventType.EndTrack, 0, events.Max(e => e.AbsoluteTime) + 1), midiTrackIndex);
                        }

                        var outputPath = ReplaceSeqWithMidi(Filename);

                        MidiFile.Export(outputPath, midi);
                        Console.WriteLine($"Wrote: {outputPath}");
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine(ex.Message);
                    }
                }
            }

            Console.ReadKey();
            return 0;
        }

        private static byte[] ApplyRiffWorkaround(byte[] bytes)
        {
            var riff = Encoding.ASCII.GetBytes("RIFF");
            var list = Encoding.ASCII.GetBytes("LIST");
            bool success = true;

            for (int i = 0; i <= (bytes.Length - riff.Length); i++)
            {
                for (int j = 0; j < riff.Length; j++)
                {
                    if (bytes[i] != riff[j])
                        success = false;
                }

                if (success)
                {
                    for (int j = 0; j < riff.Length; j++)
                    {
                        bytes[i] = list[j];
                    }
                }
            }

            success = true;

            for (int i = 0; i < riff.Length; i++)
            {
                if (bytes[i] != list[i])
                    success = false;
            }

            if ((bytes.Length >= riff.Length) && success)
            {
                for (int i = 0; i < riff.Length; i++)
                {
                    bytes[i] = riff[i];
                }
            }

            return bytes;
        }

        private static IEnumerable<byte[]> ExtractTrkcPayloads(RiffChunk root)
        {
            foreach (var payload in FindChunksById(root, "trkc"))
                yield return payload.Data;
        }

        private static IEnumerable<RiffChunk> FindChunksById(RiffChunk node, string id)
        {
            if (node.IdEquals(id))
                yield return node;

            foreach (var child in node.Children)
            {
                foreach (var hit in FindChunksById(child, id))
                    yield return hit;
            }
        }

        private static List<MidiEvent> BuildMidiEventsFromTrackPayload(byte[] payload)
        {
            var events = new List<MidiEvent>();
            long curtime = 0;
            int channel = 0;
            int curVelocity = 0;
            int curNote = 0;

            for (int offset = 0; offset + 3 < payload.Length; offset += 4)
            {
                byte b0 = payload[offset + 0];
                byte b1 = payload[offset + 1];
                byte b2 = payload[offset + 2];
                byte cmd = payload[offset + 3];

                if (cmd == 0x40)
                {
                    curtime = (long)(b0 | (b1 << 8) | (b2 << 16));
                }
                else if (cmd == 0x04)
                {
                    channel = b0 & 0x0F;
                    curVelocity = b1;
                    curNote = b2;
                }
                else if (cmd == 0x44)
                {
                    ushort delta = (ushort)(b0 | (b1 << 8));
                    int midiChannel = (channel & 0x0F) + 1;

                    if (midiChannel < 1 || midiChannel > 16)
                        continue;

                    int note = Math.Clamp(curNote, 0, 127);
                    int vel = Math.Clamp(curVelocity, 0, 127);

                    events.Add(new NoteOnEvent(curtime, midiChannel, note, vel, delta));
                    events.Add(new NoteEvent(curtime + delta, midiChannel, MidiCommandCode.NoteOff, note, 0));
                }
            }

            return events;
        }

        private static int EventSortKey(MidiEvent e)
        {
            if (e is NoteEvent ne)
            {
                if (ne.CommandCode == MidiCommandCode.NoteOff)
                    return 0;

                if (ne.CommandCode == MidiCommandCode.NoteOn && ne.Velocity == 0)
                    return 0;

                if (ne.CommandCode == MidiCommandCode.NoteOn)
                    return 1;
            }
            if (e is MetaEvent me && me.MetaEventType == MetaEventType.EndTrack)
                return 2;

            return 3;
        }

        private static string ReplaceSeqWithMidi(string inputPath)
        {
            if (inputPath.EndsWith(".SEQ", StringComparison.OrdinalIgnoreCase))
                return string.Concat(inputPath.AsSpan(0, inputPath.Length - 4), ".mid");

            throw new InvalidOperationException("Not a SEQ file.");
        }
    }

    internal static class RiffParser
    {
        public static RiffChunk ParseRoot(byte[] fileBytes)
        {
            using var ms = new MemoryStream(fileBytes, writable: false);
            using var br = new BinaryReader(ms);
            return ReadChunk(br, (int)ms.Length);
        }

        private static RiffChunk ReadChunk(BinaryReader br, int maxBytes)
        {
            int RIFFChunkHeaderLength = 8;

            if (maxBytes < RIFFChunkHeaderLength)
                throw new InvalidDataException("Truncated RIFF chunk header.");

            string id = ReadFourCC(br);
            int size = ReadInt32LE(br);

            if (size < 0)
                throw new InvalidDataException("Invalid RIFF chunk size");

            if (size > (maxBytes - RIFFChunkHeaderLength))
                size = Math.Max(0, maxBytes - RIFFChunkHeaderLength);

            string typeId;
            var children = new List<RiffChunk>();
            long dataStart = br.BaseStream.Position;
            long dataEnd = dataStart + size;
            bool isContainer = id == "RIFF" || id == "LIST";
            int chunkSize = 4;

            if (isContainer && size >= chunkSize)
            {
                typeId = ReadFourCC(br);
                long subStart = br.BaseStream.Position;

                while ((br.BaseStream.Position + RIFFChunkHeaderLength) <= dataEnd)
                {
                    int remaining = (int)(dataEnd - br.BaseStream.Position);
                    var child = ReadChunk(br, remaining);

                    children.Add(child);

                    long pos = br.BaseStream.Position;

                    if ((pos - subStart) < size && (pos % 2) == 1 && br.BaseStream.Position < dataEnd)
                        br.ReadByte();
                }

                br.BaseStream.Position = dataEnd;
            }
            else
            {
                byte[] data = br.ReadBytes(size);

                if (data.Length != size)
                    throw new InvalidDataException("Truncated RIFF chunk data.");

                if ((size % 2) == 1 && (br.BaseStream.Position < br.BaseStream.Length))
                    br.ReadByte();

                return new RiffChunk(id, size, null, data, []);
            }

            return new RiffChunk(id, size, typeId, [], children);
        }

        private static string ReadFourCC(BinaryReader br)
        {
            int length = 4;
            var bytes = br.ReadBytes(length);

            if (bytes.Length != length)
                throw new InvalidDataException("Unexpected EOF reading FourCC.");

            return Encoding.ASCII.GetString(bytes);
        }

        private static int ReadInt32LE(BinaryReader br)
        {
            int length = 4;
            Span<byte> b = stackalloc byte[length];

            if (br.Read(b) != length)
                throw new InvalidDataException("Unexpected EOF reading Int32.");

            return BinaryPrimitives.ReadInt32LittleEndian(b);
        }
    }

    internal sealed class RiffChunk(string id, int size, string? typeId, byte[] data, List<RiffChunk> children)
    {
        public string Id { get; } = id;
        public int Size { get; } = size;
        public string? TypeId { get; } = typeId;
        public byte[] Data { get; } = data;
        public List<RiffChunk> Children { get; } = children;

        public bool IdEquals(string fourCC) => string.Equals(Id, fourCC, StringComparison.Ordinal);
    }
}