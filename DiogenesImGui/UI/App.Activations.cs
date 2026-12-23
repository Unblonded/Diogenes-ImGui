using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caesar;
using CaesarConnection.Protocol;
using Diogenes.Translation;

namespace Diogenes.UI
{
    // Switching parts on for testing. Everything that is on has a time after which it is switched off again, and the
    // control unit also takes over by itself when the connection ends or this program stops answering
    public partial class App
    {
        const int LongestRisky = 20;    // seconds, for anything that can trap someone
        static readonly TimeSpan HelperIdle = TimeSpan.FromMinutes(2);

        public class RunningActivation
        {
            public string Label, Id;
            public EcuSlot Slot;                // knows the commands
            public BaseProtocol Channel;        // where they are sent
            public ActivationGroup Group;       // null for a routine
            public Dictionary<ActivationPart, double> Values;
            public byte[] StopRequest;
            public DateTime Started;
            public DateTime? Until;             // null = until stopped

            public double SecondsLeft => Until is DateTime t ? Math.Max(0, (t - DateTime.Now).TotalSeconds) : -1;
        }

        // replaced, never changed, so any thread can look at it
        public IReadOnlyList<RunningActivation> Running { get; private set; } = Array.Empty<RunningActivation>();
        readonly object RunningLock = new object();
        // not tied to drawing: a minimized window isn't drawn, but the time still has to run out
        Timer ActivationTimer;
        // a new activation waits for these, otherwise an earlier stop could overtake it and switch it off again
        volatile Task Stopping = Task.CompletedTask;

        // control units opened just for an activation, next to the ones the user opened
        readonly List<(EcuSlot slot, DateTime used)> Helpers = new List<(EcuSlot, DateTime)>();
        readonly HashSet<string> Agreed = new HashSet<string>();     // risks already confirmed for a control unit since connecting

        // what the last routines answered, by their id
        public readonly Dictionary<string, List<string>> Answers = new Dictionary<string, List<string>>();

        public RunningActivation RunningFor(string id) => Running.FirstOrDefault(r => r.Id == id);

        public RunningActivation RunningFor(ActivationPart part) => Running.FirstOrDefault(r => r.Group == part.Group && r.Values.ContainsKey(part));

        // ---------------------------------------------------------------- one-click actions

        // the control unit in this car that has the command for an action, null when none does
        public ControlUnit UnitWith(QuickAction action) => Units.FirstOrDefault(u => u.Cbf?.Actions?.Contains(action.Id) == true && u.Error is null);

        public void Start(QuickAction action)
        {
            var unit = UnitWith(action);
            if (unit is null)
            {
                return;
            }
            AskFirst(action.Risk, unit.Name, action.Label, action.Note, action.Teach, () => RunBackground(action.Label, () =>
            {
                EnsureStandingStill();
                var (slot, channel) = Reach(unit);
                var service = slot.Services.Concat(slot.Ecu.GlobalDiagServices).FirstOrDefault(s => s?.Qualifier == action.Command)
                    ?? throw new Exception($"This version of {unit.Name} doesn't have that function.");
                if (action.Output is null)
                {
                    byte[] stop = action.Stop is null ? null : slot.Ecu.GlobalDiagServices.FirstOrDefault(s => s.Qualifier == action.Stop)?.RequestBytes;
                    StartRoutine(slot, channel, action.Id, action.Label, service.RequestBytes, stop, action.Seconds, new List<DiagService> { service });
                    return;
                }
                ActivationGroup group;
                using (Tr.Use(slot.Container))
                {
                    group = ActivationCatalog.FindGroups(slot).FirstOrDefault(g => g.Services.Contains(action.Output));
                }
                var values = action.Values.Select(v => (part: group?.Parts.FirstOrDefault(p => p.Input.Qualifier == v.input), v.value)).ToList();
                if (values.Any(v => v.part is null))
                {
                    throw new Exception($"This version of {unit.Name} doesn't have that function.");
                }
                // replaces whatever else was on in the same group: half of "lower" and half of "raise" must never mix
                Switch(slot, channel, group, values.ToDictionary(v => v.part, v => v.value), action.Id, action.Label, action.Seconds);
            }));
        }

        // ---------------------------------------------------------------- parts and procedures of an open control unit

        public void Start(EcuSlot slot, ActivationPart part, double value, int seconds)
        {
            var group = part.Group;
            AskFirst(group.Risk, EcuTitle(slot), $"{part.Name}: {part.Show(value)}", null, false, () => RunBackground(part.Name, () =>
            {
                EnsureStandingStill();
                var channel = slot.Channel ?? throw new Exception("The control unit isn't connected any more.");
                // parts of one request are switched together, the ones that are on already stay on
                var before = Running.FirstOrDefault(r => r.Group?.Key == group.Key && r.Slot == slot);
                var values = before?.Group == group ? new Dictionary<ActivationPart, double>(before.Values) : new Dictionary<ActivationPart, double>();
                values[part] = value;
                Switch(slot, channel, group, values, $"{slot.Path}|{group.Key}", string.Join(", ", values.Keys.Select(p => p.Name)), seconds);
            }));
        }

        public static string IdOf(EcuSlot slot, Procedure procedure) => $"{slot.Path}|{Convert.ToHexString(procedure.Start)}";

        public void Start(EcuSlot slot, Procedure procedure)
        {
            string id = IdOf(slot, procedure);
            AskFirst(procedure.Risk, EcuTitle(slot), procedure.Name, null, !procedure.IsTest, () => RunBackground(procedure.Name, () =>
            {
                EnsureStandingStill();
                var channel = slot.Channel ?? throw new Exception("The control unit isn't connected any more.");
                StartRoutine(slot, channel, id, procedure.Name, procedure.Start, procedure.Stop, 30, procedure.Services);
            }));
        }

        // ---------------------------------------------------------------- asking

        void AskFirst(ActivationRisk risk, string unit, string what, string note, bool teach, Action go)
        {
            string text = risk switch
            {
                ActivationRisk.Crush => "This moves a part that can trap or crush someone. Nobody may be under, in or next to it, and nothing may stand in its way. Never do this with the car on a jack or lift arms.\n\nIt stops when you press Stop or Esc, but maybe not at once.",
                ActivationRisk.Engine => "This controls parts of the engine. Lever in P, parking brake on, and keep hands, hair and clothing out of the engine bay: the fan and belts can start without warning.",
                _ => "This switches or moves something in the car. Make sure nobody has their hands near it.",
            };
            if (note != null)
            {
                text = $"{note}\n\n{text}";
            }
            if (teach)
            {
                ConfirmDangerous($"{what}?", text, go);
                return;
            }
            string key = $"{unit}|{risk}";
            if (risk == ActivationRisk.None || (risk != ActivationRisk.Crush && Agreed.Contains(key)))
            {
                go();
                return;
            }
            Confirm($"{what}?", text, () =>
            {
                Agreed.Add(key);
                go();
            });
        }

        // background thread. The engine knows the speed, without it nothing can be checked
        void EnsureStandingStill()
        {
            if (Adapter is SimulatedDevice demo)
            {
                demo.Car.Park();
            }
            var channel = EcuSlots.FirstOrDefault(s => s.RequestId == 0x7E0 && s.Connected)?.Channel;
            if (channel is null && Units.FirstOrDefault(u => u.RequestId == 0x7E0 && u.Error is null) is ControlUnit engine)
            {
                try
                {
                    channel = Reach(engine, BuiltInEcus.Engine).channel;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"The speed could not be checked: {ex.Message}");
                }
            }
            byte[] answer = channel?.Send(new byte[] { 0x01, 0x0D });
            if (answer?.Length > 2 && answer[0] == 0x41 && answer[1] == 0x0D && answer[2] > 0)
            {
                throw new Exception($"The car is moving at {answer[2]} km/h. Activations only work while it stands still.");
            }
        }

        // ---------------------------------------------------------------- sending, background threads

        // the definition of a control unit's commands and a connection to it, opened when it isn't open yet
        public (EcuSlot slot, BaseProtocol channel) Reach(ControlUnit unit, string definition = null)
        {
            definition ??= unit.Cbf?.Path ?? BestDefinition(unit);
            if (Ctx.Connection is null)
            {
                throw new Exception("Connect to the car first.");
            }
            var open = EcuSlots.FirstOrDefault(s => s.RequestId == unit.RequestId && s.Connected);
            if (open != null && (!open.IsBuiltIn || open.Path == definition))
            {
                return (open, open.Channel);
            }
            EcuSlot slot;
            lock (Helpers)
            {
                int known = Helpers.FindIndex(h => h.slot.Path == definition);
                slot = known >= 0 ? Helpers[known].slot : null;
                if (known >= 0)
                {
                    Helpers[known] = (slot, DateTime.Now);
                }
            }
            if (slot is null)
            {
                using (LogBuffer.Mute())
                {
                    slot = EcuSlot.Load(definition);
                }
                lock (Helpers)
                {
                    Helpers.Add((slot, DateTime.Now));
                }
            }
            // open without its CBF, e.g. the built-in engine: its connection is good, only the definition was missing
            if (open != null)
            {
                return (slot, open.Channel);
            }
            if (!slot.Connected)
            {
                slot.Connect(Ctx.Connection, Trace);
                if (slot.Error != null)
                {
                    throw new Exception($"{unit.Name} didn't connect: {slot.Error}");
                }
            }
            return (slot, slot.Channel);
        }

        void Switch(EcuSlot slot, BaseProtocol channel, ActivationGroup group, Dictionary<ActivationPart, double> values, string id, string label, int seconds)
        {
            Stopping.Wait();
            byte[] answer = channel.Send(group.Build(values));
            if (answer.Length == 0)
            {
                // it may have worked all the same, never leave that open
                channel.Send(group.Stop);
            }
            Check(answer, (byte)(group.Template[0] + 0x40));
            Console.WriteLine($"{label}: on ({EcuTitle(slot)})");
            Remember(new RunningActivation { Label = label, Id = id, Slot = slot, Channel = channel, Group = group, Values = values, StopRequest = group.Stop }, group.Risk, seconds);
        }

        void StartRoutine(EcuSlot slot, BaseProtocol channel, string id, string label, byte[] start, byte[] stop, int seconds, List<DiagService> services)
        {
            Stopping.Wait();
            byte[] answer = channel.Send(start);
            if (answer.Length == 0 && stop != null)
            {
                channel.Send(stop);
            }
            Check(answer, 0x71);
            Console.WriteLine($"{label}: started ({EcuTitle(slot)})");
            OnMainThread(() =>
            {
                using (Tr.Use(slot.Container))
                {
                    Answers[id] = ActivationCatalog.Results(services, slot.Ecu, answer);
                }
                foreach (string line in Answers[id])
                {
                    Console.WriteLine($"  {line}");
                }
            });
            if (stop != null && seconds > 0)
            {
                Remember(new RunningActivation { Label = label, Id = id, Slot = slot, Channel = channel, StopRequest = stop }, ActivationRisk.None, seconds);
            }
        }

        static void Check(byte[] answer, byte expected)
        {
            if (answer.Length == 0)
            {
                throw new Exception("The control unit didn't answer, so it isn't known whether anything happened. Switch the ignition off and on if something stays on.");
            }
            if (answer[0] != expected)
            {
                byte code = answer.Length > 2 ? answer[2] : (byte)0;
                throw new Exception($"The control unit refused: {ServiceCategories.NegativeResponseMeaning(code)} (code 0x{code:X2}).\n\nMany parts only work with the ignition on, the engine off or the doors closed.");
            }
        }

        void Remember(RunningActivation run, ActivationRisk risk, int seconds)
        {
            run.Started = DateTime.Now;
            if (risk == ActivationRisk.Crush)
            {
                seconds = seconds <= 0 ? LongestRisky : Math.Min(seconds, LongestRisky);
            }
            run.Until = seconds > 0 ? run.Started.AddSeconds(seconds) : null;
            lock (RunningLock)
            {
                Running = Running.Where(r => r.Id != run.Id && (run.Group is null || r.Group?.Key != run.Group.Key || r.Channel != run.Channel)).Append(run).ToArray();
            }
            ActivationTimer ??= new Timer(_ => StopOverdue(), null, 200, 200);
        }

        void StopOverdue()
        {
            foreach (var run in Running.Where(r => r.Until < DateTime.Now))
            {
                Stop(run);
            }
        }

        // ---------------------------------------------------------------- stopping

        // Any thread. Not a background job like the others: stopping must work while something else is running
        public void Stop(RunningActivation run) => Stop(run, null);

        void Stop(RunningActivation run, string offLabel)
        {
            lock (RunningLock)
            {
                if (Forget(run))
                {
                    Stopping = Task.WhenAll(Stopping, Task.Run(() => SendStop(run, offLabel)));
                }
            }
        }

        bool Forget(RunningActivation run)
        {
            lock (RunningLock)
            {
                if (!Running.Contains(run))
                {
                    return false;
                }
                Running = Running.Where(r => r != run).ToArray();
                return true;
            }
        }

        void SendStop(RunningActivation run, string offLabel = null)
        {
            try
            {
                byte[] answer = run.Channel.Send(run.StopRequest);
                // not every control unit knows the stop request, but leaving the session ends all activations
                if ((answer.Length == 0 || answer[0] == 0x7F) && run.Channel is UDS session)
                {
                    session.EnterSessionNormal();
                    session.EnterSessionDiagnostic();
                }
                Console.WriteLine($"{offLabel ?? run.Label}: off");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{run.Label}: stopping failed, {ex.Message}");
                ShowMessage("Check that it is off", $"{run.Label} could not be switched off properly: {ex.Message}\n\nSwitch the ignition off if it is still on.");
            }
        }

        // one part off, the others of the same request stay on
        public void Stop(ActivationPart part)
        {
            var run = RunningFor(part);
            if (run is null)
            {
                return;
            }
            var left = run.Values.Where(v => v.Key != part).ToDictionary(v => v.Key, v => v.Value);
            Stop(run, part.Name);
            if (left.Count == 0)
            {
                return;
            }
            int seconds = run.Until is null ? 0 : Math.Max(1, (int)run.SecondsLeft);
            RunBackground(run.Label, () => Switch(run.Slot, run.Channel, run.Group, left, run.Id, string.Join(", ", left.Keys.Select(p => p.Name)), seconds));
        }

        public void StopActivations()
        {
            foreach (var run in Running)
            {
                Stop(run);
            }
        }

        // every frame: control units that were only opened for an activation are let go after a while
        void TickActivations()
        {
            if (busy || Helpers.Count == 0)
            {
                return;
            }
            List<EcuSlot> idle;
            lock (Helpers)
            {
                idle = Helpers.Where(h => DateTime.Now - h.used > HelperIdle && Running.All(r => r.Slot != h.slot)).Select(h => h.slot).ToList();
                Helpers.RemoveAll(h => idle.Contains(h.slot));
            }
            foreach (var slot in idle.Where(s => s.Connected))
            {
                Task.Run(slot.Disconnect);
            }
        }

        // the connection is about to end, everything that is on goes off first
        void CloseHelpers()
        {
            foreach (var run in Running.Where(Forget))
            {
                SendStop(run);
            }
            List<EcuSlot> open;
            lock (Helpers)
            {
                open = Helpers.Select(h => h.slot).ToList();
                Helpers.Clear();
            }
            foreach (var slot in open)
            {
                slot.Disconnect();
            }
            OnMainThread(Agreed.Clear);
        }

        // someone opened this control unit properly, two connections to one would get in each other's way
        void CloseHelper(int requestId)
        {
            List<EcuSlot> same;
            lock (Helpers)
            {
                same = Helpers.Select(h => h.slot).Where(s => s.RequestId == requestId).ToList();
                Helpers.RemoveAll(h => same.Contains(h.slot));
            }
            foreach (var slot in same)
            {
                foreach (var run in Running.Where(r => r.Slot == slot && Forget(r)))
                {
                    SendStop(run);
                }
                slot.Disconnect();
            }
        }
    }
}
