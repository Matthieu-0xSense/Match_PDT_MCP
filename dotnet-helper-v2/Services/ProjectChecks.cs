using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Hydac.PDT.Business;
using Hydac.PDT.Business.Block;
using Hydac.PDT.Business.Contracts;
using Hydac.PDT.Business.Contracts.Block;
using Hydac.PDT.Business.Contracts.Controller;
using Hydac.PDT.Business.Can;
using Hydac.PDT.Can.Business.Contracts.Model;
using Hydac.PDT.Can.Business.Contracts.Repository;
using Hydac.PDT.ViewModel;
using MatchPdt.Helper.Bootstrap;
using MatchPdt.Helper.Rpc;
using static MatchPdt.Helper.Services.ProjectModel;

namespace MatchPdt.Helper.Services
{
    /// <summary>Problems that PDT's own validation does not report. Read only.</summary>
    internal static class ProjectChecks
    {
        public static RpcResponse Run(HostBootstrap host, RpcRequest req)
        {
            var warnings = IoService.FrequencyMismatches()
                .Concat(BufferLimits())
                .Concat(ReceiveBuffers())
                .Concat(EmptyEnumerations())
                .Concat(BooleanSignals())
                .Concat(EnumSignalRanges(null))
                .ToList();
            return RpcResponse.Ok(req.Id, new { warnings });
        }

        /// <summary>
        /// A port keeps u8HwRcvSize frames between two application cycles and silently drops
        /// the rest.
        /// </summary>
        private static IEnumerable<string> ReceiveBuffers()
        {
            var links = Service<ICanMessageEcuLinkRepository>();
            var messages = Service<ICanMessageRepository>();
            var applications = Service<IEcuApplicationRepository>();
            foreach (var ecu in Agent.VirtualEcus.Where(e => !e.IsExternalEcu))
            foreach (var port in Service<IBlockRepository>().GetByEcuId<ICanPortBlock>(ecu.ObjectId))
            {
                int task = applications.GetById(port.EcuApplicationId)?.CycleTime ?? 0;
                if (task <= 0) continue;
                foreach (var buffer in port.HardwareReceiveBuffers.Where(b => b.Size > 0))
                {
                    var received = links.GetForBuffer(buffer.ObjectId)
                        .Where(l => l.VirtualEcuId == ecu.ObjectId && l.Usage == CanMessageEcuLinkUsage.Receive)
                        .Select(l => messages.GetById(l.CanMessageId)).Where(m => m != null).ToList();
                    int frames = MostFrames(received, task, port.CanBus?.Bitrate ?? 0);
                    if (frames <= buffer.Size) continue;
                    double average = received.Where(m => m.CycleTime > 0).Sum(m => (double)task / m.CycleTime);
                    yield return $"[{ecu.Name}] {port.Name}: receive buffer {buffer.Name} holds {buffer.Size} frames, but up to {frames} can " +
                        $"arrive in one {task} ms cycle if they line up (average {average.ToString("0.#", CultureInfo.InvariantCulture)}); " +
                        "frames beyond the size are lost. " + Advice(ecu, port, buffer, frames);
                }
            }
        }

        /// <summary>
        /// Hardware buffer limits from the MATCH C manual, 7.3.4 "CAN Hardware on the ECUs". For TTC5xx,
        /// PDT's validation only limits the receive side; the rest is checked in its CAN port window,
        /// so a build passes. PDT validates TTC2xxx itself.
        /// </summary>
        private static IEnumerable<string> BufferLimits()
        {
            foreach (var ecu in Agent.VirtualEcus.Where(e => !e.IsExternalEcu))
            {
                var ports = Service<IBlockRepository>().GetByEcuId<ICanPortBlock>(ecu.ObjectId).ToList();
                if (IsTtc5xx(ecu))
                    foreach (var port in ports)
                    {
                        int receive = ReceiveSize(port), send = SendSize(port);
                        if (PortIndex(port) <= 2)
                        {
                            if (receive + send > SharedMax)
                                yield return $"[{ecu.Name}] {port.Name}: hardware buffers hold {receive} receive + {send} send = " +
                                    $"{receive + send} frames, but this {ecu.TypeCode} port allows less than 64 in total. Reduce them in PDT";
                        }
                        else if (receive > 24 || send > 8)
                            yield return $"[{ecu.Name}] {port.Name}: hardware buffers hold {receive} receive and {send} send frames, " +
                                $"but this {ecu.TypeCode} port allows 24 receive and 8 send. Reduce them in PDT";
                    }
                int shared = EcuMax(ecu);
                int total = ports.Sum(p => ReceiveSize(p) + SendSize(p));
                if (total > shared)
                    yield return $"[{ecu.Name}] the CAN hardware buffers of all ports hold {total} frames, but a {ecu.TypeCode} " +
                        $"has {shared} for all its ports together. Reduce them in PDT";
            }
        }

        /// <summary>The manual wants TTC5xx ports 0 to 2 "lower than 64", receive and send together.</summary>
        private const int SharedMax = 63;

        private static bool IsTtc5xx(IVirtualEcu ecu) => ecu.EcuFamily == "TTC500";

        /// <summary>Frames shared by all ports of the older ECUs; no limit of this kind on the others.</summary>
        private static int EcuMax(IVirtualEcu ecu) =>
            Regex.IsMatch(ecu.TypeCode ?? "", @"^TTC94(?!\d)") ? 256
            : Regex.IsMatch(ecu.TypeCode ?? "", @"^TTC(30|32|50|60|71|77|90)(?!\d)") ? 128 : int.MaxValue;

        private static int ReceiveSize(ICanPortBlock port) => port.HardwareReceiveBuffers.Sum(b => b.Size);

        private static int SendSize(ICanPortBlock port) => port.HardwareSendBuffers.Sum(b => b.Size);

        /// <summary>3 for CAN_BUS3.</summary>
        private static int PortIndex(ICanPortBlock port) =>
            int.TryParse(Regex.Match(port.BusNumber ?? "", @"\d+$").Value, out int index) ? index : 0;

        /// <summary>How far a receive buffer can grow, given the other buffers.</summary>
        private static string Advice(IVirtualEcu ecu, ICanPortBlock port, IBufferBlock buffer, int frames)
        {
            int others = ReceiveSize(port) - buffer.Size;
            int max = 64;
            if (IsTtc5xx(ecu)) max = PortIndex(port) <= 2 ? SharedMax - SendSize(port) - others : 24 - others;
            else if (EcuMax(ecu) != int.MaxValue)
                max = EcuMax(ecu) - Service<IBlockRepository>().GetByEcuId<ICanPortBlock>(ecu.ObjectId)
                    .Sum(p => ReceiveSize(p) + SendSize(p)) + buffer.Size;
            else if (!Regex.IsMatch(ecu.TypeCode ?? "", @"^TTC2\d{3}")) return "Increase it in PDT, within the hardware limit of the port";
            string room = $"The {ecu.TypeCode} allows up to {max} here with the other buffers as they are";
            return max >= frames ? $"{room}. Increase it in PDT"
                : max > buffer.Size ? $"{room}, which does not cover the worst case. Increase it in PDT and spread the messages"
                : $"{room}, so it cannot grow. Reduce the other buffers or spread the messages";
        }

        /// <summary>Frames in one task cycle when all messages line up, limited to what the bus can carry.</summary>
        private static int MostFrames(List<CanMessage> received, int task, int bitrate)
        {
            var sizes = received.SelectMany(m => Enumerable.Repeat(
                // Frame without stuff bits, including the 3 bit gap.
                (m.MessageType == CanMessageType.Extended ? 67 : 47) + 8 * m.Dlc,
                m.CycleTime > 0 ? (task + m.CycleTime - 1) / m.CycleTime : 1)).OrderBy(bits => bits).ToList();
            // PDT keeps the bit rate in kbit/s, which is also bits per ms.
            if (bitrate <= 0) return sizes.Count;
            long left = (long)(bitrate >= 10000 ? bitrate / 1000 : bitrate) * task;
            return sizes.TakeWhile(bits => (left -= bits) >= 0).Count();
        }

        private static IEnumerable<string> EmptyEnumerations() =>
            DatapoolService.UserEnumerations().Where(t => t.TTypeValues.Count == 0)
                .Select(t => $"enumeration {t.TypeName} has no values; the generated .sym files then cannot be imported into TSE. " +
                    "Add a value or delete it");

        private static IEnumerable<string> BooleanSignals()
        {
            foreach (var signal in Service<ICanSignalRepository>().GetAll().Where(s => s.SizeBits > 1))
                if (Agent.DataTypes.GetById(signal.SignalDefinitionLayer.DataTypeId)?.Name == "TBOOLEAN")
                    yield return $"signal {Label(signal)} has {signal.SizeBits} bits but type TBOOLEAN; values above 1 are replaced " +
                        "by the default. Set data_type with update_can_signal";
        }

        /// <summary>The range is stored apart from the enumeration, so a new value does not widen it.</summary>
        public static IEnumerable<string> EnumSignalRanges(Guid? only)
        {
            var enumerations = DatapoolService.UserEnumerations().Where(t => only == null || t.GUID == only)
                .ToDictionary(t => t.GUID);
            var resolver = Service<IStringValueResolver>();
            foreach (var signal in Service<ICanSignalRepository>().GetAll())
            {
                var raw = signal.SignalDefinitionLayer;
                var app = signal.EcuApplicationLayer;
                if (!enumerations.TryGetValue(app.DataTypeId, out var type) && !enumerations.TryGetValue(raw.DataTypeId, out type)) continue;
                // The range applies to the raw value, so only unscaled signals compare directly.
                if (app.ScalingOffset != 0 || app.ScalingMultiplier != app.ScalingDivisor) continue;
                var min = resolver.ResolveToLong(raw.MinValue, raw.DataTypeId, signal.SizeBits);
                var max = resolver.ResolveToLong(raw.MaxValue, raw.DataTypeId, signal.SizeBits);
                var outside = type.TTypeValues.Where(v => v.ValueInt < min || v.ValueInt > max).Select(v => $"{v.Name}={v.Value}").ToList();
                if (outside.Count > 0)
                    yield return $"signal {Label(signal)} allows {raw.MinValue}..{raw.MaxValue}, so these values of {type.TypeName} are " +
                        $"replaced by the default: {string.Join(", ", outside.Take(5))}{(outside.Count > 5 ? $" and {outside.Count - 5} more" : "")}";
            }
        }

        private static string Label(CanSignal signal) =>
            $"{Service<ICanMessageRepository>().GetById(signal.OwnerId)?.Name ?? "?"}.{signal.Name}";
    }
}
