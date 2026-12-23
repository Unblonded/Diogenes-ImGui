using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CaesarConnection.ComParam;
using CaesarConnection.Protocol;
using CaesarConnection.VCI;
using CaesarConnection.VCI.Channel;

namespace Diogenes
{
    // A pretend adapter plugged into a pretend car, chosen like a real one. Everything above it (UDS, KWP, the scan,
    // faults, coding) runs exactly as it would with a real adapter, so the app can be tried and tested without a car.
    // The values are made up and roughly follow a warm engine at idle and part throttle.
    public class SimulatedDevice : BaseDevice
    {
        public const string DisplayName = "Demo car (simulated)";
        public readonly SimulatedCar Car;

        public SimulatedDevice(SimulatedCar car = null)
        {
            Car = car ?? new SimulatedCar();
            Name = DisplayName;
            Parameter = "simulated";
        }

        public override BaseChannel CreateChannel(ParameterSet cp, System.IO.TextWriter traceWriter) => new SimulatedChannel(Car, (int)cp.GetParameter(CP.Baudrate)) { TraceWriter = traceWriter };

        public override void ReleaseChannel(BaseChannel channel, ParameterSet cp = null) => channel.Dispose();

        public override CanBus OpenCanBus(int baudrate) => new SimulatedCanBus(Car);

        public override int GetPersistentHash() => 0x51AC;

        public override string ToString() => DisplayName;
    }

    class SimulatedChannel : BaseChannel
    {
        const int AnswerDelayMs = 6;
        readonly SimulatedCar Car;
        volatile bool Closed = false;

        readonly int Baudrate;

        public SimulatedChannel(SimulatedCar car, int baudrate)
        {
            Car = car;
            Baudrate = baudrate;
            TraceStopwatch.Start();
        }

        public override void Send(Envelope env)
        {
            LogMessageTransmit(env.Request);
            byte[] request = env.Request.ToArray();
            int id = (request[0] << 24) | (request[1] << 16) | (request[2] << 8) | request[3];
            // like a real OBD port: nobody answers at another speed
            var ecu = Baudrate == 500000 ? Car.Ecus.FirstOrDefault(e => e.RequestId == id) : null;
            byte[] answer = ecu?.Answer(request.Skip(4).ToArray());
            if (answer is null)
            {
                return;
            }
            byte[] message = { (byte)(ecu.ResponseId >> 24), (byte)(ecu.ResponseId >> 16), (byte)(ecu.ResponseId >> 8), (byte)ecu.ResponseId };
            message = message.Concat(answer).ToArray();
            Task.Delay(AnswerDelayMs).ContinueWith(_ =>
            {
                if (!Closed)
                {
                    LogMessageReceive(message);
                    RaiseReceiveEvent(new Envelope { Response = message });
                }
            });
        }

        public override void Dispose()
        {
            Closed = true;
            base.Dispose();
        }
    }

    class SimulatedCanBus : CanBus
    {
        readonly SimulatedCar Car;
        readonly List<(DateTime due, Frame frame)> Waiting = new List<(DateTime, Frame)>();

        public SimulatedCanBus(SimulatedCar car)
        {
            Car = car;
        }

        public override void Send(int id, byte[] data)
        {
            var ecu = Car.Ecus.FirstOrDefault(e => e.RequestId == id);
            int length = data[0];
            byte[] answer = ecu?.Answer(data.Skip(1).Take(length).ToArray());
            if (answer != null && answer.Length <= 7)
            {
                byte[] frame = new byte[8];
                frame[0] = (byte)answer.Length;
                answer.CopyTo(frame, 1);
                Waiting.Add((DateTime.Now.AddMilliseconds(ecu.AnswerDelayMs), new Frame { Id = ecu.ResponseId, Data = frame }));
            }
        }

        public override List<Frame> Receive(int timeoutMs)
        {
            var until = DateTime.Now.AddMilliseconds(timeoutMs);
            while (true)
            {
                var now = DateTime.Now;
                var due = Waiting.Where(w => w.due <= now).ToList();
                if (due.Count > 0 || now >= until)
                {
                    Waiting.RemoveAll(w => w.due <= now);
                    return due.Select(w => w.frame).ToList();
                }
                Thread.Sleep(1);
            }
        }

        public override void Dispose()
        {
        }
    }

    // one pretend control unit
    public class SimulatedEcu
    {
        public int RequestId, ResponseId;
        public bool Kwp;
        public int VariantId;
        public int AnswerDelayMs = 5;
        public string HardwareNumber, SoftwareNumber;
        // data identifiers it stores (UDS 22/2E) or local ids (KWP 21/3B)
        public readonly Dictionary<int, byte[]> Data = new Dictionary<int, byte[]>();
        // live values, looked up before Data. Keyed by the whole request in hex
        public readonly Dictionary<string, Func<byte[]>> Live = new Dictionary<string, Func<byte[]>>();
        // fault bytes exactly as they appear in the answer, 4 per fault on UDS and 3 on KWP
        public readonly List<byte[]> Faults = new List<byte[]>();
        // requests that do something, looked up by how they start. null = refuse with "conditions not correct"
        public readonly Dictionary<string, Func<byte[], byte[]>> Actions = new Dictionary<string, Func<byte[], byte[]>>();
        public readonly List<string> Received = new List<string>();     // every request, for tests

        static byte[] Refuse(byte service, byte code) => new byte[] { 0x7F, service, code };

        public byte[] Answer(byte[] request)
        {
            lock (Received)
            {
                Received.Add(Convert.ToHexString(request));
            }
            if (request.Length == 0)
            {
                return null;
            }
            byte service = request[0];
            if (Live.TryGetValue(Convert.ToHexString(request), out var live))
            {
                return live();
            }
            string text = Convert.ToHexString(request);
            foreach (var (start, action) in Actions)
            {
                if (text.StartsWith(start))
                {
                    return action(request) ?? Refuse(service, 0x22);
                }
            }
            return Kwp ? AnswerKwp(service, request) : AnswerUds(service, request);
        }

        byte[] AnswerUds(byte service, byte[] request)
        {
            int did = request.Length >= 3 ? (request[1] << 8) | request[2] : -1;
            switch (service)
            {
                case 0x10 when request.Length == 2:
                    return new byte[] { 0x50, request[1], 0x00, 0x32, 0x01, 0xF4 };
                case 0x11 when request.Length == 2:
                    return new byte[] { 0x51, request[1] };
                case 0x3E:
                    return new byte[] { 0x7E, 0x00 };
                case 0x22 when Data.TryGetValue(did, out byte[] value):
                    return new byte[] { 0x62, request[1], request[2] }.Concat(value).ToArray();
                case 0x2E when Data.TryGetValue(did, out byte[] old):
                    if (request.Length - 3 != old.Length)
                    {
                        return Refuse(service, 0x13);
                    }
                    Data[did] = request.Skip(3).ToArray();
                    return new byte[] { 0x6E, request[1], request[2] };
                case 0x22:
                case 0x2E:
                    return Refuse(service, 0x31);
                case 0x19 when request.Length == 3 && request[1] == 0x02:
                    return new byte[] { 0x59, 0x02, 0xFF }.Concat(Faults.SelectMany(f => f)).ToArray();
                case 0x14:
                    Faults.Clear();
                    return new byte[] { 0x54 };
                case 0x2F:
                case 0x31:
                    return new[] { (byte)(service + 0x40) }.Concat(request.Skip(1)).ToArray();
                case 0x04 when RequestId == 0x7E0:
                    return new byte[] { 0x44 };
                default:
                    return Refuse(service, 0x11);
            }
        }

        byte[] AnswerKwp(byte service, byte[] request)
        {
            switch (service)
            {
                case 0x10 when request.Length == 2:
                    return new byte[] { 0x50, request[1] };
                case 0x3E:
                    // KWP only knows 3E 01 and 3E 02
                    return request.Length == 2 && request[1] == 0 ? Refuse(service, 0x12) : new byte[] { 0x7E };
                case 0x1A when request.Length == 2 && request[1] == 0x86:
                    {
                        // the version number sits in bytes 12 and 13
                        byte[] answer = new byte[18];
                        answer[0] = 0x5A;
                        answer[1] = 0x86;
                        answer[12] = (byte)(VariantId >> 8);
                        answer[13] = (byte)VariantId;
                        return answer;
                    }
                case 0x1A when request.Length == 2 && Data.TryGetValue(0x1A00 | request[1], out byte[] id):
                    return new byte[] { 0x5A, request[1] }.Concat(id).ToArray();
                case 0x21 when request.Length == 2 && Data.TryGetValue(request[1], out byte[] value):
                    return new byte[] { 0x61, request[1] }.Concat(value).ToArray();
                case 0x18:
                    return new byte[] { 0x58, (byte)Faults.Count }.Concat(Faults.SelectMany(f => f)).ToArray();
                case 0x14:
                    Faults.Clear();
                    return new byte[] { 0x54, 0xFF, 0x00 };
                case 0x30:
                case 0x31:
                    return new[] { (byte)(service + 0x40) }.Concat(request.Skip(1)).ToArray();
                case 0x3B when request.Length > 2:
                    {
                        // identification (1A) and data (21) blocks are both written with 3B
                        int id = Data.ContainsKey(request[1]) ? request[1] : 0x1A00 | request[1];
                        if (!Data.TryGetValue(id, out byte[] old) || request.Length - 2 != old.Length)
                        {
                            return Refuse(service, 0x12);
                        }
                        Data[id] = request.Skip(2).ToArray();
                        return new byte[] { 0x7B, request[1] };
                    }
                case 0x1A:
                case 0x21:
                    return Refuse(service, 0x12);
                default:
                    return Refuse(service, 0x11);
            }
        }
    }

    public class SimulatedCar
    {
        const string Vin = "WDD2183000A000000";

        public readonly List<SimulatedEcu> Ecus = new List<SimulatedEcu>();
        readonly DateTime Start = DateTime.Now;

        double Time => (DateTime.Now - Start).TotalSeconds;

        // drives gently: speeds up and slows down once a minute
        double Speed => Parked ? 0 : Math.Max(0, 45 + 45 * Math.Sin(Time * 0.1));
        double Pedal => Parked ? 0 : Math.Clamp(14 + 14 * Math.Cos(Time * 0.1), 0, 100);
        double Rpm => 720 + Speed * 17 + 60 * Math.Sin(Time * 0.9);
        double Coolant => 90 + 3 * Math.Sin(Time * 0.05);
        double Oil => 98 + 4 * Math.Sin(Time * 0.03);
        double Atf => 78 + 5 * Math.Sin(Time * 0.02);
        double Volts => 14.1 + 0.1 * Math.Sin(Time * 0.4);
        int Gear => Speed < 2 ? 1 : (int)Math.Clamp(1 + Speed / 14, 1, 7);

        // it stands still for a while when a part is switched on for testing, those only work in a parked car
        DateTime ParkedUntil = DateTime.MinValue;
        bool Parked => DateTime.Now < ParkedUntil;
        public void Park() => ParkedUntil = DateTime.Now.AddMinutes(3);

        public SimulatedCar()
        {
            AddEngine();
            AddGearbox();
            AddUds(0x60A, 0x481, 0x1307, "2189000000", "2189020000", new byte[] { 0x91, 0x40, 0x2F, 0x08 });
            AddSuspension(AddUds(0x692, 0x492, 0x0203, "2125450000", "2129020000"));
            AddUds(0x693, 0x4D2, 0x0100, "2128700000", "2129020100");
            AddUds(0x6F3, 0x4DE, 0x0305, "2129005800", "2129026500", new byte[] { 0x90, 0x12, 0x15, 0x09 });
            AddUds(0x6FB, 0x4DF, 0x0116, "2129005900", "2129026600");

            // what the demo instrument cluster definition (DemoData) reads
            var cluster = Ecus.First(e => e.RequestId == 0x60A);
            cluster.Data[0x0102] = new byte[] { 0x02, 0x42, 0xF5 };
            cluster.Live["220110"] = () => new byte[] { 0x62, 0x01, 0x10, (byte)(Volts * 10), 0x00, (byte)((18 + 40) * 2) };
            cluster.Data[0x0200] = new byte[] { 0x01, 0x01, 0x00, 0x00 };
            AddService(cluster);
        }

        // Air suspension whose level follows the valves: level valve + release valve lowers a corner,
        // level valve + compressor or reservoir raises it
        void AddSuspension(SimulatedEcu suspension)
        {
            double[] level = { 2, 1, -1, 0 };
            int valves = 0;
            var last = DateTime.Now;
            void Move()
            {
                double seconds = (DateTime.Now - last).TotalSeconds;
                last = DateTime.Now;
                double speed = (valves & 0x40) != 0 ? -9 : (valves & 0x30) != 0 ? 6 : 0;    // mm per second
                for (int i = 0; i < 4; i++)
                {
                    if ((valves >> i & 1) != 0)
                    {
                        level[i] = Math.Clamp(level[i] + speed * seconds, -60, 40);
                    }
                }
            }
            suspension.Actions["2F0032"] = request =>
            {
                lock (level)
                {
                    Move();
                    valves = request[3] == 0x03 && request.Length > 4 ? request[4] : 0;
                }
                return new byte[] { 0x6F, 0x00, 0x32, request[3] };
            };
            suspension.Live["220002"] = () =>
            {
                lock (level)
                {
                    Move();
                    byte[] a = new byte[13];
                    a[0] = 0x62;
                    a[2] = 0x02;
                    for (int i = 0; i < 4; i++)
                    {
                        a[3 + i * 2] = 125;                         // sensor voltage
                        a[4 + i * 2] = (byte)(127 + level[i]);
                    }
                    a[11] = 60;
                    a[12] = (byte)((valves & 0x20) != 0 ? 130 : 95);
                    return a;
                }
            };
        }

        // what the service indicator knows, and resetting it
        void AddService(SimulatedEcu cluster)
        {
            int kilometers = -640, days = 21;
            (int, int)? before = null;
            var history = new List<(int mileage, int distance, int days)> { (24210, 24210, 371), (48655, 24445, 360), (72390, 23735, 365) };
            static byte[] Three(int value) => new[] { (byte)(value >> 16), (byte)(value >> 8), (byte)value };

            cluster.Live["220302"] = () => new byte[] { 0x62, 0x03, 0x02 }.Concat(Three(kilometers)).Concat(Word(days)).Concat(Encoding.ASCII.GetBytes("B4"))
                .Concat(new byte[] { 0x03, 0x01, 0x00, 0x00 }).Concat(Three(655)).ToArray();
            cluster.Actions["31010306"] = request =>
            {
                before = (kilometers, days);
                history.Add((96900, 24510, 344));
                kilometers = 25000;
                days = 365;
                return new byte[] { 0x71, 0x01, 0x03, 0x06, 0x00 };
            };
            cluster.Actions["31010308"] = request =>
            {
                if (before is null)
                {
                    return null;
                }
                (kilometers, days) = before.Value;
                before = null;
                history.RemoveAt(history.Count - 1);
                return new byte[] { 0x71, 0x01, 0x03, 0x08, 0x00 };
            };
            cluster.Actions["31010304"] = request =>
            {
                int number = request.Length > 4 ? request[4] : 0;
                if (number < 1 || number > history.Count)
                {
                    return new byte[] { 0x7F, 0x31, 0x31 };
                }
                var entry = history[number - 1];
                byte[] a = new byte[24];
                new byte[] { 0x71, 0x01, 0x03, 0x04, (byte)number }.CopyTo(a, 0);
                Word(number).CopyTo(a, 5);
                Three(entry.mileage).CopyTo(a, 7);
                Three(entry.distance).CopyTo(a, 10);
                Word(entry.days).CopyTo(a, 13);
                a[23] = (byte)(number == history.Count && before != null ? 0x03 : number == history.Count ? 0x01 : 0x00);
                return a;
            };
        }

        SimulatedEcu AddUds(int request, int response, int variant, string hardware, string software, params byte[][] faults)
        {
            var ecu = new SimulatedEcu { RequestId = request, ResponseId = response, VariantId = variant, HardwareNumber = hardware, SoftwareNumber = software };
            ecu.Data[0xF100] = new byte[] { 0x00, (byte)(variant >> 8), (byte)variant, 0x03 };
            ecu.Data[0xF111] = Encoding.ASCII.GetBytes(hardware);
            ecu.Data[0xF121] = Encoding.ASCII.GetBytes(software);
            ecu.Data[0xF190] = Encoding.ASCII.GetBytes(Vin);
            ecu.Faults.AddRange(faults);
            Ecus.Add(ecu);
            return ecu;
        }

        static byte[] Word(double value) => new[] { (byte)((int)value >> 8), (byte)(int)value };

        void AddEngine()
        {
            // P0128 confirmed and P0456 pending
            var engine = AddUds(0x7E0, 0x7E8, 0x0A12, "2789060000", "2789030000", new byte[] { 0x01, 0x28, 0x00, 0x08 }, new byte[] { 0x04, 0x56, 0x00, 0x04 });
            var pids = new Dictionary<int, Func<byte[]>>
            {
                { 0x01, () => new byte[] { (byte)(engine.Faults.Count > 0 ? 0x81 : 0x00), 0x07, 0xE5, 0x00 } },
                { 0x04, () => new[] { (byte)(Pedal * 2.2 + 40) } },
                { 0x05, () => new[] { (byte)(Coolant + 40) } },
                { 0x06, () => new[] { (byte)(128 + 3 * Math.Sin(Time)) } },
                { 0x07, () => new byte[] { 131 } },
                { 0x08, () => new[] { (byte)(128 + 3 * Math.Cos(Time)) } },
                { 0x09, () => new byte[] { 126 } },
                { 0x0B, () => new[] { (byte)(35 + Pedal * 2) } },
                { 0x0C, () => Word(Rpm * 4) },
                { 0x0D, () => new[] { (byte)Speed } },
                { 0x0E, () => new[] { (byte)((12 + 64) * 2) } },
                { 0x0F, () => new byte[] { 34 + 40 } },
                { 0x10, () => Word((4 + Rpm * Pedal / 900) * 100) },
                { 0x11, () => new[] { (byte)(Pedal * 2.55) } },
                { 0x1F, () => Word(600 + Time) },
                { 0x21, () => Word(0) },
                { 0x2F, () => new byte[] { 158 } },
                { 0x30, () => new byte[] { 24 } },
                { 0x31, () => Word(812) },
                { 0x33, () => new byte[] { 100 } },
                { 0x42, () => Word(Volts * 1000) },
                { 0x46, () => new byte[] { 18 + 40 } },
                { 0x49, () => new[] { (byte)(Pedal * 2.55) } },
                { 0x5C, () => new[] { (byte)(Oil + 40) } },
                { 0x5E, () => Word((1.1 + Pedal * 0.35) * 20) },
            };
            foreach (var (pid, value) in pids)
            {
                engine.Live[$"01{pid:X2}"] = () => new byte[] { 0x41, (byte)pid }.Concat(value()).ToArray();
            }
            // which readings are supported, 32 per block, the last bit points to the next block
            for (int block = 0; block < 0x60; block += 0x20)
            {
                byte[] mask = new byte[4];
                foreach (int pid in pids.Keys.Where(p => p > block && p <= block + 0x20).Append(block < 0x40 ? block + 0x20 : -1).Where(p => p > 0))
                {
                    int bit = pid - block - 1;
                    mask[bit / 8] |= (byte)(0x80 >> (bit % 8));
                }
                byte id = (byte)block;
                engine.Live[$"01{block:X2}"] = () => new byte[] { 0x41, id }.Concat(mask).ToArray();
            }
            engine.Live["0902"] = () => new byte[] { 0x49, 0x02, 0x01 }.Concat(Encoding.ASCII.GetBytes(Vin)).ToArray();
            engine.Live["0904"] = () => new byte[] { 0x49, 0x04, 0x01 }.Concat(Encoding.ASCII.GetBytes("2789030000000000")).ToArray();
        }

        void AddGearbox()
        {
            // P0741 stored, not present now
            var gearbox = new SimulatedEcu { RequestId = 0x7E1, ResponseId = 0x7E9, Kwp = true, VariantId = 0x8403 };
            gearbox.Faults.Add(new byte[] { 0x07, 0x41, 0x20 });
            gearbox.Data[0x1A90] = Encoding.ASCII.GetBytes(Vin);
            gearbox.Live["2130"] = () =>
            {
                double slip = 12 + 8 * Math.Sin(Time * 0.7);
                bool standing = Speed < 2;
                byte[] a = new byte[24];
                a[0] = 0x61;
                a[1] = 0x30;
                Word(slip).CopyTo(a, 2);
                Word(10).CopyTo(a, 4);
                Word(2600).CopyTo(a, 6);
                a[8] = (byte)(standing ? 0 : 3);    // lock-up clutch open or slipping
                a[9] = 7;                           // lever in D
                a[12] = (byte)((Gear << 4) | Gear);
                a[13] = (byte)(Atf + 50);
                Word(140 + Pedal * 4).CopyTo(a, 14);
                Word(150 + Pedal * 4).CopyTo(a, 16);
                Word(Speed * 8).CopyTo(a, 18);
                return a;
            };
            gearbox.Live["2131"] = () => new byte[] { 0x61, 0x31 }.Concat(new[] { Rpm - 20, Speed * 8, Rpm - 15, Rpm, Speed * 8, Speed * 8, Speed * 8, Speed * 8, Speed, Speed }.SelectMany(Word)).ToArray();
            gearbox.Live["2133"] = () => new byte[] { 0x61, 0x33 }.Concat(new double[] { 6200, 0, 5900, 6100, 0, 0, 8400, 2600 }.SelectMany(Word)).ToArray();
            gearbox.Live["2134"] = () => new byte[] { 0x61, 0x34 }.Concat(Word(Volts * 1000)).Concat(Word(9000)).Concat(Word(5000)).Concat(Word(500)).Append((byte)0).Concat(Word(Atf * 10)).ToArray();
            // shifts per grade (two records), then the two worst shifts
            gearbox.Data[0xDA] = new byte[] { 0, 1, 6, 31, 88, 42, 0, 0, 2, 12, 40, 19 }.Concat(Word(8400)).Concat(new byte[] { 5, 0x41 }).Concat(Word(620)).Concat(Word(180)).Concat(Word(8412))
                .Concat(new byte[] { 6, 0x42 }).Concat(Word(900)).Concat(Word(210)).Concat(Word(8460)).ToArray();
            Ecus.Add(gearbox);
        }
    }
}
