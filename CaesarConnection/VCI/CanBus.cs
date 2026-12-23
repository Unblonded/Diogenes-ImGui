using System;
using System.Collections.Generic;

namespace CaesarConnection.VCI
{
    // Raw CAN frames without ISO-TP, only used to find out which control units answer
    public abstract class CanBus : IDisposable
    {
        public struct Frame
        {
            public int Id;
            public byte[] Data;
        }

        public abstract void Send(int id, byte[] data);

        // everything that arrived, waiting up to the given time for the first frame
        public abstract List<Frame> Receive(int timeoutMs);

        public abstract void Dispose();
    }
}
