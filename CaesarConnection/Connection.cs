using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CaesarConnection.ComParam;
using CaesarConnection.Protocol;
using CaesarConnection.VCI;


namespace CaesarConnection
{
    public class Connection : IDisposable
    {
        BaseDevice Device;

        public static Connection Create(BaseDevice device /*, string physicalProtocol, string diagnosticProtocol, Dictionary<string, int> comParameters*/) 
        {
            Connection connection = new Connection
            {
                // VCI device
                Device = device,
            };
            device.OpenVCI();
            return connection;
        }

        public BaseProtocol OpenChannel(string physicalProtocol, string diagnosticProtocol, Dictionary<string, int> cpDictionary, System.IO.TextWriter traceWriter, bool passive = false)
        {
            return BaseProtocol.Create(physicalProtocol, diagnosticProtocol, Device, cpDictionary, traceWriter, passive);
        }

        // raw CAN frames, for finding out which control units answer. Close every ECU channel first,
        // J2534 adapters can't run raw CAN next to ISO-TP on the same bus
        public CanBus OpenCanBus(int baudrate)
        {
            return Device.OpenCanBus(baudrate);
        }

        // keeps the bus open between ECUs while many of them are visited one after another
        public bool KeepBusOpen
        {
            get => Device.KeepBusOpen;
            set => Device.KeepBusOpen = value;
        }

        public void Dispose() 
        {
            this.Device?.Dispose();
            this.Device = null;
        }

        public static BaseDevice[] GetDevices() 
        {
            return BaseDevice.GetDevices();
        }
    }
}
