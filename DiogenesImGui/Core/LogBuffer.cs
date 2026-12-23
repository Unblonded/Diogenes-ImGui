using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Diogenes
{
    // Thread-safe TextWriter that collects whole lines so ImGui can draw them each frame.
    // Replaces the old TextboxWriter, which needed a WinForms TextBox and a timer.
    public class LogBuffer : TextWriter
    {
        const int MaxLines = 5000;

        readonly object WriteLock = new object();
        readonly List<string> Lines = new List<string>();
        StringBuilder PartialLine = new StringBuilder();

        // bumped on every completed line, lets the UI know when to auto-scroll
        public int Version { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        // drops everything the calling thread prints until the returned object is disposed.
        // Other threads keep logging, so a background job can be quiet without losing their messages
        [ThreadStatic] static int MuteDepth;

        public static IDisposable Mute()
        {
            MuteDepth++;
            return new Unmute();
        }

        sealed class Unmute : IDisposable
        {
            public void Dispose() => MuteDepth--;
        }

        public override void Write(char value)
        {
            if (MuteDepth > 0)
            {
                return;
            }
            lock (WriteLock)
            {
                if (value == '\n')
                {
                    CommitLine();
                }
                else if (value != '\r')
                {
                    PartialLine.Append(value);
                }
            }
        }

        public override void Write(string value)
        {
            if (value is null)
            {
                return;
            }
            foreach (char c in value)
            {
                Write(c);
            }
        }

        void CommitLine()
        {
            Lines.Add(PartialLine.ToString());
            PartialLine = new StringBuilder();
            if (Lines.Count > MaxLines)
            {
                Lines.RemoveRange(0, Lines.Count - MaxLines);
            }
            Version++;
        }

        // what the connection code notes down for itself, not worth showing as the latest message
        static readonly string[] Internal = { "InitializeTesterPresent", "Exiting physical init", "EnterSessionDiagnostic", "EnterSessionNormal" };

        public string LastLine()
        {
            lock (WriteLock)
            {
                for (int i = Lines.Count - 1; i >= 0 && i > Lines.Count - 50; i--)
                {
                    if (Lines[i].Length > 0 && !Array.Exists(Internal, Lines[i].StartsWith) && !Lines[i].Contains("is not supported by this ECU, trying"))
                    {
                        return Lines[i];
                    }
                }
                return "";
            }
        }

        // copies the current lines so the render thread never iterates a list that another thread is appending to
        public List<string> Snapshot()
        {
            lock (WriteLock)
            {
                var result = new List<string>(Lines);
                if (PartialLine.Length > 0)
                {
                    result.Add(PartialLine.ToString());
                }
                return result;
            }
        }

        public void Clear()
        {
            lock (WriteLock)
            {
                Lines.Clear();
                PartialLine = new StringBuilder();
                Version++;
            }
        }
    }
}
