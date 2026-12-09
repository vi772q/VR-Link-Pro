using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VRLinkPro
{
    public enum UsbNegotiatedSpeed
    {
        NotDetected = -1,
        LowSpeed = 0,     // USB 1.0 (1.5 Mbps)
        FullSpeed = 1,    // USB 1.1 (12 Mbps)
        HighSpeed = 2,    // USB 2.0 (480 Mbps)
        SuperSpeed = 3    // USB 3.x (5+ Gbps)
    }

    public sealed class UsbSpeedDetectionResult
    {
        public bool Found { get; init; }
        public UsbNegotiatedSpeed Speed { get; init; } = UsbNegotiatedSpeed.NotDetected;
        public ushort VendorId { get; init; }
        public ushort ProductId { get; init; }
        public int PortNumber { get; init; }
        public string HubPath { get; init; } = "";
        public string Error { get; init; } = "";

        public bool IsUsb2OrSlower => Found && Speed <= UsbNegotiatedSpeed.HighSpeed;
        public bool IsUsb3OrFaster => Found && Speed >= UsbNegotiatedSpeed.SuperSpeed;

        public string SpeedLabelAr => Speed switch
        {
            UsbNegotiatedSpeed.SuperSpeed => "USB 3.x (SuperSpeed 5+ Gbps)",
            UsbNegotiatedSpeed.HighSpeed => "USB 2.0 (HighSpeed 480 Mbps)",
            UsbNegotiatedSpeed.FullSpeed => "USB 1.1 (FullSpeed 12 Mbps)",
            UsbNegotiatedSpeed.LowSpeed => "USB 1.0 (LowSpeed 1.5 Mbps)",
            _ => "غير محدد"
        };
    }

    /// <summary>
    /// Native Windows USB hub port speed detector using IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX.
    /// Detects Meta/Oculus headsets (VID 0x2833) without needing Admin privileges or external tools.
    /// </summary>
    public static class UsbSpeedDetector
    {
        private const ushort MetaVendorId = 0x2833;
        private const uint DigcfPresent = 0x00000002;
        private const uint DigcfDeviceInterface = 0x00000010;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;

        private const uint IoctlUsbGetNodeInformation = 0x00220408;
        private const uint IoctlUsbGetNodeConnectionInformationEx = 0x00220448;

        private static readonly Guid GuidDevinterfaceUsbHub = new("F18A0E88-C30C-11D0-8815-00A0C906BED8");

        [StructLayout(LayoutKind.Sequential)]
        private struct SpDeviceInterfaceData
        {
            public int CbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SetupDiGetClassDevs(
            ref Guid classGuid,
            IntPtr enumerator,
            IntPtr hwndParent,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet,
            IntPtr deviceInfoData,
            ref Guid interfaceClassGuid,
            uint memberIndex,
            ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(
            IntPtr deviceInfoSet,
            ref SpDeviceInterfaceData deviceInterfaceData,
            IntPtr deviceInterfaceDetailData,
            uint deviceInterfaceDetailDataSize,
            out uint requiredSize,
            IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            int nInBufferSize,
            byte[] lpOutBuffer,
            int nOutBufferSize,
            out int lpBytesReturned,
            IntPtr lpOverlapped);

        public static UsbSpeedDetectionResult DetectQuestUsbSpeed()
        {
            IntPtr devInfo = IntPtr.Zero;
            try
            {
                Guid hubGuid = GuidDevinterfaceUsbHub;
                devInfo = SetupDiGetClassDevs(ref hubGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
                if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
                {
                    return new UsbSpeedDetectionResult { Found = false, Error = "SetupDiGetClassDevs failed" };
                }

                UsbSpeedDetectionResult bestMatch = null;
                uint index = 0;
                while (true)
                {
                    var ifaceData = new SpDeviceInterfaceData { CbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                    if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hubGuid, index, ref ifaceData))
                        break;
                    index++;

                    SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                    if (reqSize == 0 || reqSize > 4096) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize is 8 on x64 and 6 on x86
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, detailBuf, reqSize, out _, IntPtr.Zero))
                            continue;

                        string hubPath = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                        if (string.IsNullOrEmpty(hubPath)) continue;

                        var hit = ScanHubForMetaDevice(hubPath);
                        if (hit != null)
                        {
                            // Prefer SuperSpeed if multiple entries ever appear
                            if (bestMatch == null || hit.Speed > bestMatch.Speed)
                                bestMatch = hit;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailBuf);
                    }
                }

                return bestMatch ?? new UsbSpeedDetectionResult { Found = false };
            }
            catch (Exception ex)
            {
                return new UsbSpeedDetectionResult { Found = false, Error = ex.Message };
            }
            finally
            {
                if (devInfo != IntPtr.Zero && devInfo != new IntPtr(-1))
                    SetupDiDestroyDeviceInfoList(devInfo);
            }
        }

        private static UsbSpeedDetectionResult ScanHubForMetaDevice(string hubPath)
        {
            using var handle = CreateFile(hubPath, GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) return null;

            byte[] nodeInfo = new byte[76];
            if (!DeviceIoControl(handle, IoctlUsbGetNodeInformation, nodeInfo, nodeInfo.Length, nodeInfo, nodeInfo.Length, out int returned, IntPtr.Zero) || returned < 7)
                return null;

            // USB_HUB_NODE: 0 = UsbHub, 1 = UsbMIParent
            if (BitConverter.ToInt32(nodeInfo, 0) != 0)
                return null;

            int numPorts = nodeInfo[6];
            if (numPorts <= 0 || numPorts > 64) return null;

            // USB_NODE_CONNECTION_INFORMATION_EX (Pack=1):
            //   0..3   ConnectionIndex (ULONG)
            //   4..21  USB_DEVICE_DESCRIPTOR (18 bytes: idVendor @ 12, idProduct @ 14)
            //   22     CurrentConfigurationValue (UCHAR)
            //   23     Speed (UCHAR: 0=Low, 1=Full, 2=High/USB2, 3=Super/USB3+)
            //   24     DeviceIsHub (BOOLEAN)
            //   25..26 DeviceAddress (USHORT)
            //   27..30 NumberOfOpenPipes (ULONG)
            //   31..34 ConnectionStatus (ULONG: 1=DeviceConnected)
            UsbSpeedDetectionResult hubBest = null;
            byte[] connBuf = new byte[2048];
            for (int port = 1; port <= numPorts; port++)
            {
                Array.Clear(connBuf, 0, connBuf.Length);
                BitConverter.TryWriteBytes(connBuf.AsSpan(0, 4), port);

                if (!DeviceIoControl(handle, IoctlUsbGetNodeConnectionInformationEx, connBuf, connBuf.Length, connBuf, connBuf.Length, out int bytesRet, IntPtr.Zero))
                    continue;
                if (bytesRet < 35) continue;

                int connStatus = BitConverter.ToInt32(connBuf, 31);
                if (connStatus != 1) continue; // Not DeviceConnected

                bool isHub = connBuf[24] != 0;
                if (isHub) continue;

                ushort vid = BitConverter.ToUInt16(connBuf, 12);
                ushort pid = BitConverter.ToUInt16(connBuf, 14);
                if (vid != MetaVendorId) continue;

                byte rawSpeed = connBuf[23];
                var speed = rawSpeed switch
                {
                    0 => UsbNegotiatedSpeed.LowSpeed,
                    1 => UsbNegotiatedSpeed.FullSpeed,
                    2 => UsbNegotiatedSpeed.HighSpeed,
                    >= 3 => UsbNegotiatedSpeed.SuperSpeed
                };

                var candidate = new UsbSpeedDetectionResult
                {
                    Found = true,
                    Speed = speed,
                    VendorId = vid,
                    ProductId = pid,
                    PortNumber = port,
                    HubPath = hubPath
                };
                if (hubBest == null || candidate.Speed > hubBest.Speed)
                    hubBest = candidate;
            }

            return hubBest;
        }
    }
}
