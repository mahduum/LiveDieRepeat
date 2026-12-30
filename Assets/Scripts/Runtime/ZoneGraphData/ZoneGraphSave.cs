using System;
using System.Collections.Generic;
using System.IO;
using Data;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Saves what the player did to the roads: roads and junctions made in the game, replaced baked roads, closed lanes and lights. The graph is
       not saved, it is built from the roads. */
    public static class ZoneGraphSave
    {
        private const uint Magic = 0x5A475244; // "DRGZ"
        /* 2: timers of roads. */
        private const int Version = 3;
        private const ulong BakedBit = 1ul << 63;

        private struct Road
        {
            public ZoneRoad Data;
            public int Profile;
            public ZoneRoadPoint[] Points;
            public ZoneJunctionEntry[] Entries;
            public int[] EntryProfiles;
            public int NextEntryId;
            public ZoneLaneTimer[] Timers;
        }

        private sealed class Content
        {
            public ulong LastId;
            public ulong[] Replaced;
            public (ulong id, ZoneLaneDesc[] lanes, bool hasOwnLanes)[] Profiles;
            public Road[] Roads;
            public LaneKey[] ClosedLanes;
        }

        public static void Write(EntityManager entities, BinaryWriter writer)
        {
            using var stream = new MemoryStream();
            using (var body = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) WriteBody(entities, body);
            byte[] bytes = stream.ToArray();
            // a file that cannot be read must fail now, not when the player loads it
            using (var check = new BinaryReader(new MemoryStream(bytes))) ParseBody(check, Version);
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(bytes.Length);
            writer.Write(Checksum(bytes));
            writer.Write(bytes);
        }

        /* Replaces all roads made in the game by the saved ones and builds the graph at once: call it behind a loading screen, after the scenes with baked
           roads are loaded. Then place the agents (ZoneGraphAgents.Place). `profiles` are the lane profiles of the game: a road gets the
           current version of its profile, or the saved one if the game does not have it any more or the player added lanes. Throws InvalidDataException for a damaged file
           before anything is changed. */
        public static void Read(World world, BinaryReader reader, IEnumerable<ZoneLaneProfile> profiles = null)
        {
            var content = Parse(reader);
            var entities = world.EntityManager;

            // everything that can fail comes first
            var current = new Dictionary<ulong, ZoneLaneProfile>();
            if (profiles != null)
            {
                foreach (var profile in profiles)
                {
                    if (profile != null && profile.Id != 0 && profile._lanes != null) current[profile.Id] = profile;
                }
            }
            var blobs = new BlobAssetReference<LaneProfileBlobAsset>[content.Profiles.Length];
            ref var registry = ref ZoneGraphRoads.GetRegistry(entities);
            for (int i = 0; i < blobs.Length; i++)
            {
                var (id, lanes, hasOwnLanes) = content.Profiles[i];
                var blob = !hasOwnLanes && current.TryGetValue(id, out var profile) ? profile.CreateBlob() : LaneProfileBlobAsset.Create(lanes, id);
                blobs[i] = registry.GetOwnedProfile(blob, hasOwnLanes);
                blob.Dispose();
            }

            using (var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRuntimeRoad>().Build(entities)) entities.DestroyEntity(query);

            ZoneGraphRoads.ForgetLaneStates(entities);
            foreach (var key in content.ClosedLanes) ZoneGraphRoads.SetLaneClosed(entities, key, true);

            registry = ref ZoneGraphRoads.GetRegistry(entities); // entities were destroyed since
            registry.LastId = math.max(registry.LastId, content.LastId);
            registry.ResetReplaced(content.Replaced);

            foreach (var road in content.Roads)
            {
                var data = road.Data;
                Entity entity;
                if (road.Profile >= 0) data.Profile = blobs[road.Profile];
                if (data.Type == ZoneShapeType.Junction)
                {
                    for (int i = 0; i < road.Entries.Length; i++) road.Entries[i].Profile = blobs[road.EntryProfiles[i]];
                    using var entries = new NativeArray<ZoneJunctionEntry>(road.Entries, Allocator.Temp);
                    entity = ZoneGraphRoads.Create(entities, data, entries);
                    entities.SetComponentData(entity, new ZoneRuntimeRoad { NextEntryId = road.NextEntryId });
                }
                else
                {
                    using var points = new NativeArray<ZoneRoadPoint>(road.Points, Allocator.Temp);
                    entity = ZoneGraphRoads.Create(entities, data, points);
                }
                if (road.Timers.Length == 0) continue;
                using var timers = new NativeArray<ZoneLaneTimer>(road.Timers, Allocator.Temp);
                entities.AddBuffer<ZoneLaneTimer>(entity).AddRange(timers);
            }
            ZoneGraphBuildSystem.CompleteBuild(world);
        }

        private static void WriteBody(EntityManager entities, BinaryWriter writer)
        {
            ref var registry = ref ZoneGraphRoads.GetRegistry(entities);
            writer.Write(registry.LastId);
            using var replaced = registry.Replaced.ToNativeArray(Allocator.Temp);
            replaced.Sort(); // equal states give equal files
            writer.Write(replaced.Length);
            foreach (ulong id in replaced) writer.Write(id);

            writer.Write(registry.Profiles.Length);
            for (int p = 0; p < registry.Profiles.Length; p++)
            {
                var profile = registry.Profiles[p];
                writer.Write(profile.Value.Id);
                writer.Write(registry.HasOwnLanes[p]);
                ref var lanes = ref profile.Value.LaneDescriptions;
                writer.Write(lanes.Length);
                for (int i = 0; i < lanes.Length; i++)
                {
                    writer.Write(lanes[i]._width);
                    writer.Write((byte)lanes[i]._direction);
                    writer.Write(lanes[i]._tags.Mask);
                    writer.Write(lanes[i]._id);
                }
            }

            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRuntimeRoad, ZoneRoad>().Build(entities);
            var roads = new List<Entity>(query.ToEntityArray(Allocator.Temp));
            roads.Sort((a, b) => entities.GetComponentData<ZoneRoad>(a).Id.CompareTo(entities.GetComponentData<ZoneRoad>(b).Id));
            writer.Write(roads.Count);
            foreach (var entity in roads)
            {
                var road = entities.GetComponentData<ZoneRoad>(entity);
                writer.Write(road.Id);
                writer.Write((byte)road.Type);
                writer.Write(road.IsClosed);
                writer.Write(road.Tags.Mask);
                int timerCount = entities.HasBuffer<ZoneLaneTimer>(entity) ? entities.GetBuffer<ZoneLaneTimer>(entity, true).Length : 0;
                writer.Write(timerCount);
                for (int i = 0; i < timerCount; i++)
                {
                    var timer = entities.GetBuffer<ZoneLaneTimer>(entity, true)[i];
                    writer.Write(timer.LaneFilter.AnyTags.Mask);
                    writer.Write(timer.LaneFilter.AllTags.Mask);
                    writer.Write(timer.LaneFilter.NotTags.Mask);
                    writer.Write(timer.OpenSeconds);
                    writer.Write(timer.StoppedSeconds);
                    writer.Write(timer.Offset);
                }
                if (road.Type == ZoneShapeType.Junction)
                {
                    writer.Write(entities.GetComponentData<ZoneRuntimeRoad>(entity).NextEntryId);
                    var entries = entities.GetBuffer<ZoneJunctionEntry>(entity, true);
                    writer.Write(entries.Length);
                    foreach (var entry in entries)
                    {
                        Write(writer, entry.Position);
                        Write(writer, entry.Forward);
                        Write(writer, entry.Up);
                        writer.Write(registry.Profiles.IndexOf(entry.Profile));
                        writer.Write(entry.ReverseProfile);
                        writer.Write((byte)entry.Restrictions);
                        writer.Write(entry.Id);
                        writer.Write(entry.RoadId);
                        writer.Write(entry.AtRoadStart);
                    }
                    continue;
                }
                writer.Write(registry.Profiles.IndexOf(road.Profile));
                var points = entities.GetBuffer<ZoneRoadPoint>(entity, true);
                writer.Write(points.Length);
                foreach (var point in points)
                {
                    Write(writer, point.Position);
                    Write(writer, point.HandleIn);
                    Write(writer, point.HandleOut);
                    Write(writer, point.Up);
                    writer.Write(point.Id);
                    writer.Write(point.Path);
                }
            }

            using var closed = ZoneGraphRoads.GetClosedLanes(entities).ToNativeArray(Allocator.Temp);
            closed.Sort();
            writer.Write(closed.Length);
            foreach (var key in closed)
            {
                writer.Write(key.Road);
                writer.Write(key.StartEntry);
                writer.Write(key.EndEntry);
                writer.Write(key.Ordinal);
            }
        }

        private static Content Parse(BinaryReader reader)
        {
            try
            {
                Check(reader.ReadUInt32() == Magic, "not a road file");
                int version = reader.ReadInt32();
                Check(version >= 1 && version <= Version, $"unknown version {version}");
                int length = reader.ReadInt32();
                ulong checksum = reader.ReadUInt64();
                Check(length >= 0, "negative length");
                byte[] bytes = ReadBytes(reader, length);
                Check(Checksum(bytes) == checksum, "wrong checksum");
                using var body = new BinaryReader(new MemoryStream(bytes));
                return ParseBody(body, version);
            }
            catch (EndOfStreamException)
            {
                throw new InvalidDataException("Road file: incomplete");
            }
        }

        /* In pieces: a damaged length must not ask for gigabytes. */
        private static byte[] ReadBytes(BinaryReader reader, int length)
        {
            using var stream = new MemoryStream();
            while (stream.Length < length)
            {
                byte[] piece = reader.ReadBytes(math.min(length - (int)stream.Length, 1 << 20));
                Check(piece.Length > 0, "incomplete");
                stream.Write(piece, 0, piece.Length);
            }
            return stream.ToArray();
        }

        private static Content ParseBody(BinaryReader reader, int version)
        {
            var content = new Content { LastId = reader.ReadUInt64() };
            Check((content.LastId & BakedBit) == 0, "id counter");
            content.Replaced = new ulong[Count(reader, 8)];
            for (int i = 0; i < content.Replaced.Length; i++) content.Replaced[i] = reader.ReadUInt64();
            var replaced = new HashSet<ulong>(content.Replaced);

            content.Profiles = new (ulong, ZoneLaneDesc[], bool)[Count(reader, version >= 3 ? 13 : 12)];
            for (int i = 0; i < content.Profiles.Length; i++)
            {
                ulong id = reader.ReadUInt64();
                bool hasOwnLanes = version >= 3 && reader.ReadBoolean();
                var lanes = new ZoneLaneDesc[Count(reader, 11)];
                for (int k = 0; k < lanes.Length; k++)
                {
                    lanes[k] = new ZoneLaneDesc { _width = reader.ReadSingle(), _direction = (ZoneLaneDirection)reader.ReadByte(), _tags = new ZoneGraphTagMask(reader.ReadUInt32()), _id = reader.ReadUInt16() };
                    Check(lanes[k]._width >= 0f && math.isfinite(lanes[k]._width) && lanes[k]._direction <= ZoneLaneDirection.Backward, "lane");
                }
                content.Profiles[i] = (id, lanes, hasOwnLanes);
            }

            content.Roads = new Road[Count(reader, 18)];
            var ids = new HashSet<ulong>();
            for (int i = 0; i < content.Roads.Length; i++)
            {
                var road = new Road { Profile = -1 };
                road.Data.Id = reader.ReadUInt64();
                road.Data.Type = (ZoneShapeType)reader.ReadByte();
                road.Data.IsClosed = reader.ReadBoolean();
                road.Data.Tags = new ZoneGraphTagMask(reader.ReadUInt32());
                road.Timers = new ZoneLaneTimer[version >= 2 ? Count(reader, 24) : 0];
                for (int k = 0; k < road.Timers.Length; k++)
                {
                    road.Timers[k].LaneFilter.AnyTags.Mask = reader.ReadUInt32();
                    road.Timers[k].LaneFilter.AllTags.Mask = reader.ReadUInt32();
                    road.Timers[k].LaneFilter.NotTags.Mask = reader.ReadUInt32();
                    float3 times = ReadFloat3(reader);
                    Check(times.x >= 0f && times.y >= 0f, "timer");
                    (road.Timers[k].OpenSeconds, road.Timers[k].StoppedSeconds, road.Timers[k].Offset) = (times.x, times.y, times.z);
                }
                bool isBaked = (road.Data.Id & BakedBit) != 0;
                Check(road.Data.Id != 0 && ids.Add(road.Data.Id) && (!isBaked || replaced.Contains(road.Data.Id)), "road id");
                Check(road.Data.Type <= ZoneShapeType.Junction, "road type");
                if (!isBaked) content.LastId = math.max(content.LastId, road.Data.Id);
                if (road.Data.Type == ZoneShapeType.Junction)
                {
                    road.NextEntryId = reader.ReadInt32();
                    var entryIds = new HashSet<ushort>();
                    road.Entries = new ZoneJunctionEntry[Count(reader, 53)];
                    road.EntryProfiles = new int[road.Entries.Length];
                    for (int k = 0; k < road.Entries.Length; k++)
                    {
                        road.Entries[k] = new ZoneJunctionEntry { Position = ReadFloat3(reader), Forward = ReadFloat3(reader), Up = ReadFloat3(reader) };
                        road.EntryProfiles[k] = ReadProfile(reader, content);
                        road.Entries[k].ReverseProfile = reader.ReadBoolean();
                        road.Entries[k].Restrictions = (ZoneLaneRestrictions)reader.ReadByte();
                        road.Entries[k].Id = reader.ReadUInt16();
                        Check(road.Entries[k].Id < road.NextEntryId && entryIds.Add(road.Entries[k].Id), "junction entry");
                        road.Entries[k].RoadId = reader.ReadUInt64();
                        road.Entries[k].AtRoadStart = reader.ReadBoolean();
                    }
                }
                else
                {
                    road.Profile = ReadProfile(reader, content);
                    road.Points = new ZoneRoadPoint[Count(reader, 52)];
                    for (int k = 0; k < road.Points.Length; k++)
                    {
                        road.Points[k] = new ZoneRoadPoint
                        {
                            Position = ReadFloat3(reader), HandleIn = ReadFloat3(reader), HandleOut = ReadFloat3(reader), Up = ReadFloat3(reader),
                            Id = reader.ReadUInt16(), Path = reader.ReadUInt16(),
                        };
                    }
                }
                content.Roads[i] = road;
            }

            content.ClosedLanes = new LaneKey[Count(reader, 16)];
            for (int i = 0; i < content.ClosedLanes.Length; i++)
            {
                content.ClosedLanes[i] = new LaneKey { Road = reader.ReadUInt64(), StartEntry = reader.ReadUInt16(), EndEntry = reader.ReadUInt16(), Ordinal = reader.ReadUInt32() };
            }
            return content;
        }

        /* A length that the rest of the file can hold, so that a damaged one does not ask for gigabytes. */
        private static int Count(BinaryReader reader, int minElementSize)
        {
            int count = reader.ReadInt32();
            long left = reader.BaseStream.Length - reader.BaseStream.Position;
            Check(count >= 0 && (long)count * minElementSize <= left, "length");
            return count;
        }

        private static int ReadProfile(BinaryReader reader, Content content)
        {
            int index = reader.ReadInt32();
            Check(index >= 0 && index < content.Profiles.Length, "profile");
            return index;
        }

        private static float3 ReadFloat3(BinaryReader reader)
        {
            var value = new float3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            Check(math.all(math.isfinite(value)), "number");
            return value;
        }

        private static void Write(BinaryWriter writer, float3 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
        }

        private static void Check(bool isValid, string problem)
        {
            if (!isValid) throw new InvalidDataException("Road file: " + problem);
        }

        private static unsafe ulong Checksum(byte[] bytes)
        {
            fixed (byte* data = bytes)
            {
                uint2 hash = xxHash3.Hash64(data, bytes.Length);
                return hash.x | (ulong)hash.y << 32;
            }
        }
    }
}
