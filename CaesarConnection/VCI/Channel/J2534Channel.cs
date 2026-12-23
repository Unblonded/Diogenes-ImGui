using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CaesarConnection.ComParam;
using CaesarConnection.Protocol;
using SAE.J2534;

namespace CaesarConnection.VCI.Channel
{
    public class J2534Channel : BaseChannel
    {
        SAE.J2534.Channel PhysicalChannel;
        ParameterSet ComParams;
        CancellationTokenSource MessageLoopCancellationToken = new CancellationTokenSource();
        Task MessageLoopTask;
        bool disposed = false;

        // one flow control filter per ECU using this channel: response id -> J2534 filter id
        readonly Dictionary<int, int> EcuFilters = new Dictionary<int, int>();
        readonly object FilterLock = new object();
        readonly object TxLock = new object();
        public int Baudrate { get; private set; }

        public J2534Channel(Device PhysicalDevice, ParameterSet cp) 
        {
            TraceStopwatch.Start();

            ComParams = cp;
            Console.WriteLine($"Opening J2534Channel");
            int baudrate = (int)ComParams.GetParameter(CP.Baudrate);
            Baudrate = baudrate;

            // ISOTP mode and ConnectFlag.CAN_ID_BOTH are currently hardcoded, need to check if this is fetched from comparam
            PhysicalChannel = PhysicalDevice.GetChannel(SAE.J2534.Protocol.ISO15765, (Baud)baudrate, ConnectFlag.CAN_ID_BOTH);
            Console.WriteLine($"Target Voltage: {PhysicalChannel.MeasureBatteryVoltage()} mV");

            PhysicalChannel.ClearMsgFilters();
            AddEcu(cp);
            SetIsoTpTimings();

            PhysicalChannel.ClearRxBuffer();
            PhysicalChannel.ClearTxBuffer();
            // reading locks the adapter, so a long wait here would hold up every request
            PhysicalChannel.DefaultRxTimeout = 5;
            MessageLoopTask = Task.Run(MessageLoop);
        }

        private void MessageLoop() 
        {
            bool reported = false;
            while (!MessageLoopCancellationToken.IsCancellationRequested) 
            {
                bool received = false;
                try
                {
                    received = Receive();
                    reported = false;
                }
                catch (Exception ex)
                {
                    // e.g. the cable was unplugged. Say so once instead of silently never answering again
                    if (!reported && !MessageLoopCancellationToken.IsCancellationRequested)
                    {
                        reported = true;
                        Console.WriteLine($"The adapter stopped answering: {ex.Message}");
                    }
                }
                // j2534-specific poll interval, should be fairly quick if the mailbox is empty
                if (!received)
                {
                    MessageLoopCancellationToken.Token.WaitHandle.WaitOne(reported ? 500 : 5);
                }
            }
        }

        // starts listening to another ECU on this channel (returns quietly if it already is)
        public void AddEcu(ParameterSet ecuParams)
        {
            int requestId = (int)ecuParams.GetParameter(CP.CanPhysReqId);
            int responseId = (int)ecuParams.GetParameter(CP.CanRespUSDTId);
            byte[] reqIdBytes = new byte[4];
            byte[] respIdBytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(reqIdBytes, requestId);
            BinaryPrimitives.WriteInt32BigEndian(respIdBytes, responseId);

            MessageFilter filter = new MessageFilter();
            filter.FilterType = Filter.FLOW_CONTROL_FILTER;
            filter.Mask = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF };
            filter.Pattern = respIdBytes;
            filter.FlowControl = reqIdBytes;
            filter.TxFlags = TxFlag.ISO15765_FRAME_PAD;

            lock (FilterLock)
            {
                if (EcuFilters.ContainsKey(responseId))
                {
                    return;
                }
                EcuFilters[responseId] = PhysicalChannel.StartMsgFilter(filter);
            }

            Console.WriteLine($"Configured filter, Pattern {BitConverter.ToString(respIdBytes)},  FlowControl {BitConverter.ToString(reqIdBytes)}");
        }

        public int EcuCount
        {
            get
            {
                lock (FilterLock)
                {
                    return EcuFilters.Count;
                }
            }
        }

        // stops listening to an ECU; returns true when the channel should stay open, because other ECUs
        // still use it or the next one is about to (keepOpen)
        public bool RemoveEcu(ParameterSet ecuParams, bool keepOpen = false)
        {
            int responseId = (int)ecuParams.GetParameter(CP.CanRespUSDTId);
            lock (FilterLock)
            {
                if ((EcuFilters.Count > 1 || keepOpen) && EcuFilters.TryGetValue(responseId, out int filterId))
                {
                    try
                    {
                        PhysicalChannel.StopMsgFilter(filterId);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Could not remove filter: {ex.Message}");
                    }
                    EcuFilters.Remove(responseId);
                    return true;
                }
                return false;
            }
        }

        public void SetIsoTpTimings()
        {
            List<SConfig> config = new List<SConfig>();
            if (ComParams.HasParameter(CP.StMinOverride))
            {
                int stminTx = (int)ComParams.GetParameter(CP.StMinOverride);
                config.Add(new SConfig(Parameter.STMIN_TX, stminTx));
            }

            // block size
            if (ComParams.HasParameter(CP.BlockSize))
            {
                int isotpBlocksize = (int)ComParams.GetParameter(CP.BlockSize);
                config.Add(new SConfig(Parameter.ISO15765_BS, isotpBlocksize));
            }

            // isotp stmin
            if (ComParams.HasParameter(CP.StMin))
            {
                int isotpStmin = (int)ComParams.GetParameter(CP.StMin);
                config.Add(new SConfig(Parameter.ISO15765_STMIN, isotpStmin));
            }

            // debug: view values
            foreach (var configRow in config) 
            {
                Console.WriteLine($"{configRow.Parameter} : {configRow.Value}");
            }
            PhysicalChannel.SetConfig(config.ToArray());
        }

        public override void Dispose()
        {
            if (disposed) { return; }
            Console.WriteLine($"Closing J2534Channel");
            disposed = true;
            MessageLoopCancellationToken.Cancel();
            // the loop still uses the channel. Not waited for when the loop itself is what's closing it
            if (MessageLoopTask != null && Task.CurrentId != MessageLoopTask.Id)
            {
                MessageLoopTask.Wait(1000);
            }
            try
            {
                PhysicalChannel.ClearMsgFilters();
            }
            finally
            {
                PhysicalChannel.Dispose();
            }
        }

        public override void Send(Envelope e)
        {
            // this specific msg creation arrangement is required to include frame_pad
            // normally 0x00000040 (ISO15765_FRAME_PAD)
            // some ecus (e.g. ic204) will survive without frame_pad, others (e.g. CRD3) will not accept those frames
            try
            {
                Message msg = new Message(e.Request, TxFlag.ISO15765_FRAME_PAD);
                // several ECUs (and their tester present timers) can share this channel
                lock (TxLock)
                {
                    PhysicalChannel.SendMessage(msg);
                }
            }
            catch (Exception ex) 
            {
                string log = $"Exception raised from physical channel: {ex.Message}";
                Console.WriteLine(log);
                // System.Exception: 'Exception raised from physical channel: GetLastError failed with result: TIMEOUT'
                throw new Exception(log);
            }
            
            // Console.WriteLine($"sent to phys channel");

            // log to trace
            LogMessageTransmit(e.Request);
        }

        // true when a message arrived
        public bool Receive() 
        {
            GetMessageResults result = PhysicalChannel.GetMessage();

            // Console.WriteLine($"rx result = {result.Result} count {result.Messages.Length}");
            // no data available
            if (result.Result == ResultCode.BUFFER_EMPTY || result.Messages.Length == 0) 
            {
                return false;
            }

            foreach (var message in result.Messages)
            {
                // Console.WriteLine($"rx result msg = {BitConverter.ToString(message.Data)} flags {message.RxStatus}");
                // frame was acknowledged on the bus, not needed
                if ((message.RxStatus & RxFlag.TX_INDICATION) > 0)
                {
                    continue;
                }
                // j2534 device is still processing an inbound message
                if ((message.RxStatus & RxFlag.START_OF_MESSAGE) > 0)
                {
                    continue;
                }
                // if there is still no content, warn and discard the message
                if (message.Data.Length == 0) 
                {
                    Console.WriteLine($"Received a zero-length message with rxflags {message.FlagsAsInt:X8}");
                    continue;
                }
                // if there's only an id and no content, warn and discard the message
                if (message.Data.Length == 4)
                {
                    Console.WriteLine($"Received an ID only with rxflags {message.FlagsAsInt:X8}");
                    continue;
                }

                // log to trace
                LogMessageReceive(message.Data);

                Envelope env = new Envelope()
                {
                    Response = message.Data,
                };
                RaiseReceiveEvent(env);

            }
            return true;
        }

        public override void ReloadIsoTpTimings()
        {
            SetIsoTpTimings();
        }
    }
}
