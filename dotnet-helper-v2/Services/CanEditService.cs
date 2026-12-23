using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hydac.PDT.Business.Can;
using Hydac.PDT.Business.Datapool;
using Hydac.PDT.Business;
using Hydac.PDT.Can.Business.Contracts.Message;
using Hydac.PDT.Can.Business.Contracts.Model;
using Hydac.PDT.Can.Business.Contracts.Repository;
using Hydac.PDT.Can.Business.Contracts.Signal;
using MatchPdt.Helper.Bootstrap;
using MatchPdt.Helper.Rpc;
using static MatchPdt.Helper.Services.ProjectModel;

namespace MatchPdt.Helper.Services
{
    /// <summary>Edit and delete CAN messages, add/edit/delete their signals.</summary>
    internal static class CanEditService
    {
        private static ICanMessageRepository Messages => Service<ICanMessageRepository>();
        private static ICanSignalRepository Signals => Service<ICanSignalRepository>();

        private static CanMessage FindMessage(string name)
        {
            var found = Messages.GetAll().Where(m => Same(m.Name, name)).ToList();
            if (found.Count == 1) return found[0];
            throw new ArgumentException(found.Count == 0 ? $"message '{name}' not found"
                : $"{found.Count} messages are named '{name}'");
        }

        private static CanSignal FindSignal(CanMessage message, string name)
        {
            var found = Signals.GetForOwner(message.Id).Where(s => Same(s.Name, name)).ToList();
            if (found.Count == 1) return found[0];
            throw new ArgumentException($"signal '{name}' not found in {message.Name}. Signals: " +
                string.Join(", ", Signals.GetForOwner(message.Id).Select(s => s.Name)));
        }

        private static void RefuseMux(CanMessage message)
        {
            if (message.IsMuxed) throw new ArgumentException($"{message.Name} is multiplexed; edit it in PDT");
        }

        private static object Describe(CanMessage message) => new
        {
            name = message.Name,
            can_id = message.CanId,
            message_type = message.MessageType.ToString(),
            dlc = message.Dlc,
            cycle_time = message.CycleTime,
            description = message.Description,
            signals = Signals.GetForOwner(message.Id).OrderBy(s => s.StartBit).Select(Describe).ToList(),
        };

        private static object Describe(CanSignal s) => new
        {
            name = s.Name,
            start_bit = s.StartBit,
            size_bits = s.SizeBits,
            data_type = Agent.DataTypes.GetById(s.SignalDefinitionLayer.DataTypeId)?.Name,
            app_data_type = Agent.DataTypes.GetById(s.EcuApplicationLayer.DataTypeId)?.Name,
            unit = s.SignalDefinitionLayer.Unit,
            description = s.SignalDefinitionLayer.Description,
            offset = s.EcuApplicationLayer.ScalingOffset,
            multiplier = s.EcuApplicationLayer.ScalingMultiplier,
            divisor = s.EcuApplicationLayer.ScalingDivisor,
        };

        public static RpcResponse UpdateMessage(HostBootstrap host, RpcRequest req)
        {
            var message = FindMessage(Require(req, "name"));
            var service = Service<IMessageService>();
            CanMessage Current() => Messages.GetById(message.Id);

            if (Has(req, "can_id"))
            {
                int id = req.GetIntParam("can_id");
                if (id < 0 || id > 0x1FFFFFFF) throw new ArgumentException("can_id must be 0..0x1FFFFFFF");
                var other = Messages.GetForBus(message.BusId).FirstOrDefault(m => m.Id != message.Id && m.CanId == id);
                if (other != null) throw new ArgumentException($"CAN ID 0x{id:X} is already used by {other.Name} on this bus");
                var type = id > 0x7FF ? CanMessageType.Extended : CanMessageType.Standard;
                // An 11-bit id is legal in an extended frame, so only ever widen here.
                Touch();
                if (type == CanMessageType.Extended) service.SetType(Current(), type);
                Touch();
                service.SetCanId(Current(), id);
            }
            if (Has(req, "dlc"))
            {
                int dlc = req.GetIntParam("dlc");
                if (dlc < 0 || dlc > 8) throw new ArgumentException("dlc must be 0..8");
                var last = Signals.GetForOwner(message.Id).Select(s => s.StartBit + s.SizeBits).DefaultIfEmpty(0).Max();
                if (last > dlc * 8) throw new ArgumentException($"signals use {last} bits, more than {dlc} bytes");
                Touch();
                service.SetDlc(Current(), dlc);
            }
            if (Has(req, "cycle_time"))
            {
                int time = req.GetIntParam("cycle_time");
                if (time < 0) throw new ArgumentException("cycle_time must not be negative");
                Touch();
                service.SetCycleTime(Current(), time);
            }
            if (Has(req, "description"))
            {
                Touch();
                service.SetDescription(Current(), req.GetStringParam("description"));
            }
            var newName = req.GetStringParam("new_name");
            if (newName.Length > 0)
            {
                RequireCName(newName, "message name");
                if (Messages.GetAll().Any(m => m.Id != message.Id && Same(m.Name, newName)))
                    throw new ArgumentException($"message '{newName}' already exists");
                Touch();
                service.SetName(Current(), newName);
            }
            var direction = req.GetStringParam("direction");
            if (direction.Length > 0)
            {
                if (!Enum.TryParse<CanMessageEcuLinkUsage>(direction, true, out var usage))
                    throw new ArgumentException($"direction must be one of: {string.Join(", ", Enum.GetNames(typeof(CanMessageEcuLinkUsage)))}");
                Touch();
                Service<ICanMessageEcuLinkService>().SetNewUsage(message.Id, FindEcu(req.GetStringParam("ecu")).ObjectId, usage);
            }
            host.SaveProject();
            return RpcResponse.Ok(req.Id, Describe(Current()));
        }

        public static RpcResponse DeleteMessage(HostBootstrap host, RpcRequest req)
        {
            var message = FindMessage(Require(req, "name"));
            var signals = Signals.GetForOwner(message.Id).Select(s => s.Name).ToList();
            Touch();
            Service<ICanMessageLifeCycleManager>().DeleteMessage(message.Id);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, new { deleted = message.Name, signals });
        }

        private static IDataType FindType(string name) =>
            Agent.DataTypes.CanDataTypes.FirstOrDefault(t => Same(t.Name, name))
            ?? throw new ArgumentException($"data type '{name}' not available for CAN. Available: " +
                string.Join(", ", Agent.DataTypes.CanDataTypes.Select(t => t.Name)));

        private static string DefaultType(int bits) =>
            bits <= 1 ? "TBOOLEAN" : bits <= 8 ? "TUINT8" : bits <= 16 ? "TUINT16" : "TUINT32";

        public static RpcResponse AddSignal(HostBootstrap host, RpcRequest req)
        {
            var message = FindMessage(Require(req, "message"));
            RefuseMux(message);
            var name = Require(req, "name");
            RequireCName(name, "signal name");
            if (Signals.GetForOwner(message.Id).Any(s => Same(s.Name, name)))
                throw new ArgumentException($"signal '{name}' already exists in {message.Name}");
            int bits = req.GetIntParam("size_bits");
            var type = FindType(DefaultType(bits));
            var signal = new CanSignal(message.Id, req.GetIntParam("start_bit"), name, type.ObjectId, type.ObjectId)
                .With(sizeBits: bits);
            CheckLayout(message, signal);
            Touch();
            Signals.Add(signal);
            Apply(message, signal.Id, req, isNew: true);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, Describe(Signals.GetById(signal.Id)));
        }

        public static RpcResponse UpdateSignal(HostBootstrap host, RpcRequest req)
        {
            var message = FindMessage(Require(req, "message"));
            RefuseMux(message);
            var signal = FindSignal(message, Require(req, "name"));
            var newName = req.GetStringParam("new_name");
            if (newName.Length > 0)
            {
                RequireCName(newName, "signal name");
                if (Signals.GetForOwner(message.Id).Any(s => s.Id != signal.Id && Same(s.Name, newName)))
                    throw new ArgumentException($"signal '{newName}' already exists in {message.Name}");
                Touch();
                Service<ISignalService>().SetName(signal, newName);
            }
            Apply(message, signal.Id, req, isNew: false);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, Describe(Signals.GetById(signal.Id)));
        }

        public static RpcResponse DeleteSignal(HostBootstrap host, RpcRequest req)
        {
            var message = FindMessage(Require(req, "message"));
            RefuseMux(message);
            var signal = FindSignal(message, Require(req, "name"));
            Touch();
            Signals.Remove(signal.Id);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, new { deleted = signal.Name, message = message.Name });
        }

        private static void CheckLayout(CanMessage message, CanSignal signal)
        {
            int end = signal.StartBit + signal.SizeBits;
            if (signal.SizeBits < 1 || signal.SizeBits > 64) throw new ArgumentException("size_bits must be 1..64");
            if (signal.StartBit < 0 || end > message.Dlc * 8)
                throw new ArgumentException($"bits {signal.StartBit}..{end - 1} do not fit in {message.Dlc} bytes");
            var clash = Signals.GetForOwner(message.Id).FirstOrDefault(s =>
                s.Id != signal.Id && s.StartBit < end && signal.StartBit < s.StartBit + s.SizeBits);
            if (clash != null)
                throw new ArgumentException($"bits {signal.StartBit}..{end - 1} overlap {clash.Name} " +
                    $"({clash.StartBit}..{clash.StartBit + clash.SizeBits - 1})");
        }

        private static void Apply(CanMessage message, Guid id, RpcRequest req, bool isNew)
        {
            var service = Service<ISignalService>();
            CanSignal Current() => Signals.GetById(id);

            var typeName = req.GetStringParam("data_type");
            var appTypeName = req.GetStringParam("app_data_type");
            int bits = Has(req, "size_bits") ? req.GetIntParam("size_bits") : Current().SizeBits;
            if (typeName.Length > 0)
            {
                // Both layers follow the raw type unless the caller splits them.
                var type = FindType(typeName);
                Touch();
                service.SetSignalLayerDataTypeId(Current(), type.ObjectId);
                if (appTypeName.Length == 0) SetAppType(service, Current, type);
                if (!Has(req, "size_bits")) bits = Current().SizeBits;
            }
            else if (!isNew && Has(req, "size_bits") && bits != Current().SizeBits)
            {
                var layer = Agent.DataTypes.GetById(Current().SignalDefinitionLayer.DataTypeId);
                if (layer != null && layer.IsFixedSize && bits > layer.SizeInBit)
                    throw new ArgumentException($"{bits} bits do not fit {layer.Name}; pass data_type too");
            }
            if (appTypeName.Length > 0) SetAppType(service, Current, FindType(appTypeName));

            // SetSizeBits ignores fixed-size types, so narrower widths go through With().
            int start = Has(req, "start_bit") ? req.GetIntParam("start_bit") : Current().StartBit;
            var placed = Current().With(startBit: start, sizeBits: bits);
            CheckLayout(message, placed);
            Touch();
            Signals.Update(placed);

            if (Has(req, "unit"))
            {
                var unit = req.GetStringParam("unit");
                Touch();
                service.SetUnit(Current(), unit);
                service.SetApplicationLayerScalingUnit(Current(), unit);
                service.SetServiceToolLayerScalingUnit(Current(), unit);
            }
            if (Has(req, "description")) service.SetDescription(Current(), req.GetStringParam("description"));
            if (Has(req, "offset")) service.SetApplicationLayerScalingOffset(Current(), req.GetIntParam("offset"));
            if (Has(req, "multiplier")) service.SetApplicationLayerScalingMultiplier(Current(), NotZero(req, "multiplier"));
            if (Has(req, "divisor")) service.SetApplicationLayerScalingDivisor(Current(), NotZero(req, "divisor"));
        }

        private static void SetAppType(ISignalService service, Func<CanSignal> current, IDataType type)
        {
            Touch();
            service.SetApplicationLayerDataTypeId(current(), type.ObjectId);
            service.SetServiceToolLayerDataTypeId(current(), type.ObjectId);
        }

        private static int NotZero(RpcRequest req, string name)
        {
            int value = req.GetIntParam(name);
            return value != 0 ? value : throw new ArgumentException($"{name} must not be 0");
        }
    }
}
