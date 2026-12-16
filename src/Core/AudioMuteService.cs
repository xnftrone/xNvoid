using System.Runtime.InteropServices;

namespace XNvoid.Core;

/// <summary>
/// Per-application CoreAudio WASAPI session muting so hidden chat/utility apps
/// cannot leak notification chimes ("滴滴" / ping sounds) into OBS desktop audio tracks.
/// </summary>
internal sealed class AudioMuteService
{
    private readonly object _sync = new();
    private readonly HashSet<uint> _mutedByUs = [];

    public void Reconcile(IReadOnlySet<uint> targetMutePids)
    {
        lock (_sync)
        {
            if (targetMutePids.Count == 0 && _mutedByUs.Count == 0)
                return;

            EnumerateSessions((pid, simpleVol) =>
            {
                if (targetMutePids.Contains(pid))
                {
                    if (simpleVol.GetMute(out bool alreadyMuted) == 0 && !alreadyMuted)
                    {
                        if (simpleVol.SetMute(true, Guid.Empty) == 0)
                        {
                            _mutedByUs.Add(pid);
                        }
                    }
                }
                else if (_mutedByUs.Contains(pid))
                {
                    simpleVol.SetMute(false, Guid.Empty);
                    _mutedByUs.Remove(pid);
                }
            });

            // Clean up exited PIDs that had no active sessions left
            if (targetMutePids.Count == 0)
                _mutedByUs.Clear();
        }
    }

    public void RestoreAll()
    {
        lock (_sync)
        {
            if (_mutedByUs.Count == 0) return;
            EnumerateSessions((pid, simpleVol) =>
            {
                if (_mutedByUs.Contains(pid))
                {
                    simpleVol.SetMute(false, Guid.Empty);
                }
            });
            _mutedByUs.Clear();
        }
    }

    private static void EnumerateSessions(Action<uint, ISimpleAudioVolume> visitor)
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            Type? comType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
            if (comType == null) return;
            enumerator = Activator.CreateInstance(comType) as IMMDeviceEnumerator;
            if (enumerator == null) return;

            // Check both eMultimedia (1) and eCommunications (2) default render endpoints
            var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (int role in new[] { 1, 2 })
            {
                if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, role, out IMMDevice? device) != 0 || device == null)
                    continue;

                try
                {
                    if (device.GetId(out string devId) == 0 && !seenDeviceIds.Add(devId))
                        continue;

                    Guid iidMgr = typeof(IAudioSessionManager2).GUID;
                    if (device.Activate(ref iidMgr, 0x17 /* CLSCTX_ALL */, 0, out object? mgrObj) != 0 ||
                        mgrObj is not IAudioSessionManager2 mgr)
                        continue;

                    try
                    {
                        if (mgr.GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum) != 0 || sessionEnum == null)
                            continue;

                        try
                        {
                            if (sessionEnum.GetCount(out int count) != 0) continue;
                            for (int i = 0; i < count; i++)
                            {
                                if (sessionEnum.GetSession(i, out IAudioSessionControl? ctrl) != 0 || ctrl == null)
                                    continue;
                                try
                                {
                                    if (ctrl is IAudioSessionControl2 ctrl2 &&
                                        ctrl2.GetProcessId(out uint pid) == 0 &&
                                        pid != 0 &&
                                        ctrl is ISimpleAudioVolume vol)
                                    {
                                        visitor(pid, vol);
                                    }
                                }
                                finally
                                {
                                    Marshal.ReleaseComObject(ctrl);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(sessionEnum);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(mgr);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }
        }
        catch { }
        finally
        {
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out nint ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
        int OpenPropertyStore(uint stgmAccess, out nint ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int GetAudioSessionControl(nint AudioSessionGuid, uint StreamFlags, out nint SessionControl);
        int GetSimpleAudioVolume(nint AudioSessionGuid, uint StreamFlags, out nint AudioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? SessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int SessionCount);
        [PreserveSig] int GetSession(int SessionCount, out IAudioSessionControl? Session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl { }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        int GetState(out int pRetVal);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, [In] ref Guid EventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, [In] ref Guid EventContext);
        int GetGroupingParam(out Guid pRetVal);
        int SetGroupingParam([In] ref Guid Override, [In] ref Guid EventContext);
        int RegisterAudioSessionNotification(nint NewNotifications);
        int UnregisterAudioSessionNotification(nint NewNotifications);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, [MarshalAs(UnmanagedType.LPStruct)] Guid EventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, [MarshalAs(UnmanagedType.LPStruct)] Guid EventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
