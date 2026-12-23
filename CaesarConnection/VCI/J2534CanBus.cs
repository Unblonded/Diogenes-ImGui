using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using SAE.J2534;

namespace CaesarConnection.VCI
{
    public class J2534CanBus : CanBus
    {
        readonly SAE.J2534.Channel PhysicalChannel;
        bool disposed = false;

        public J2534CanBus(Device device, int baudrate)
        {
            PhysicalChannel = device.GetChannel(SAE.J2534.Protocol.CAN, (Baud)baudrate, ConnectFlag.NONE);
            try
            {
                PhysicalChannel.ClearMsgFilters();
                // diagnostic answers use the ids 400-7FF. Skipping the rest keeps the cable from drowning in normal
                // traffic on cars where the OBD port isn't behind a gateway
                PhysicalChannel.StartMsgFilter(new MessageFilter
                {
                    FilterType = Filter.PASS_FILTER,
                    Mask = new byte[] { 0x00, 0x00, 0x04, 0x00 },
                    Pattern = new byte[] { 0x00, 0x00, 0x04, 0x00 },
                    FlowControl = new byte[4],
                });
                PhysicalChannel.ClearRxBuffer();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public override void Send(int id, byte[] data)
        {
            byte[] raw = new byte[4 + data.Length];
            BinaryPrimitives.WriteInt32BigEndian(raw, id);
            data.CopyTo(raw, 4);
            PhysicalChannel.SendMessage(new Message(raw, TxFlag.NONE));
        }

        public override List<Frame> Receive(int timeoutMs)
        {
            var frames = new List<Frame>();
            int wait = timeoutMs;
            while (true)
            {
                GetMessageResults result = PhysicalChannel.GetMessages(1, wait);
                if (result.Messages.Length == 0)
                {
                    return frames;
                }
                foreach (var message in result.Messages)
                {
                    // skip the echo of our own frames
                    if ((message.RxStatus & RxFlag.TX_MSG_TYPE) == 0 && message.Data.Length > 4)
                    {
                        frames.Add(new Frame { Id = BinaryPrimitives.ReadInt32BigEndian(message.Data), Data = message.Data.AsSpan(4).ToArray() });
                    }
                }
                wait = 0;
            }
        }

        public override void Dispose()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            PhysicalChannel.Dispose();
        }
    }
}
