namespace Drilling.Common.Interface
{
    public enum EN_EQP_MODULE { Melsec }
    public enum EN_INTERFACE_TYPE { MelsecNet }
    public sealed record ST_INTERFACE_DATA(int Number, string NickName, EN_INTERFACE_TYPE InterfaceType, IReadOnlyList<string> Arguments);
    public sealed record ST_INTERFACE_CONNECT_OPTION(int TimeoutMs, int RetryCount);
    public static class CInterfaceConnectOption
    {
        internal static ST_INTERFACE_CONNECT_OPTION Parse(ST_INTERFACE_DATA data) => new(1000, 0);
    }

    public sealed class CInterfaceManager
    {
        public bool Online { get; set; } = true;
        private readonly ST_INTERFACE_DATA _data = new(0, "TEST", EN_INTERFACE_TYPE.MelsecNet, ["1", "1", "1"]);
        public ST_INTERFACE_DATA? GetInterfaceData(EN_EQP_MODULE module, int number) => number == 0 ? _data : null;
        public bool IsSimul(EN_EQP_MODULE module, int number) => false;
        public bool IsConnect(EN_EQP_MODULE module, int number) => Online;
        public void UpdateMelsecCommunicationState(int number, bool connected, string command, string result, string error) { }
        public IReadOnlyDictionary<string, double> GetStageMotionSimulationFeedback(int number) => new Dictionary<string, double>();
    }

    internal sealed class MemoryApi : CMelsecNetApi
    {
        public volatile short Alive;
        public volatile int RunAble;
        public volatile bool Fault;
        public override int Open(short channelNo, out int path) { path = 1; return 0; }
        public override int Close(int path) => 0;
        public override int SendEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
            => throw new InvalidOperationException("Unexpected PLC write");
        public override int ReceiveEx(int path, int network, int station, int deviceType, int deviceNo, ref int size, short[] data)
        {
            if (Fault) return -1;
            if (size != 4 || data.Length != 2) throw new InvalidOperationException("Expected two words");
            var raw = deviceNo switch
            {
                0x4000 => Alive,
                0x400A => RunAble,
                _ => throw new InvalidOperationException("Unexpected address")
            };
            data[0] = unchecked((short)raw);
            data[1] = unchecked((short)(raw >> 16));
            return 0;
        }
    }
}

namespace Drilling.Common.Log
{
    using Drilling.Common.Interface;
    public sealed class CLogManager
    {
        public void WriteInterfaceCommand(EN_EQP_MODULE module, string name, string header, string detail, string value = "") { }
        public void WriteInterfaceError(EN_EQP_MODULE module, string name, string header, string detail) { }
    }
}
