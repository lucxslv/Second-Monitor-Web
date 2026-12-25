#pragma once

#include <windows.h>
#include <wdf.h>
#include <IddCx.h>
#include <cstdint>

namespace DualWeb::Idd
{
    struct TargetMode
    {
        uint32_t Width;
        uint32_t Height;
        uint32_t RefreshRateHz;
    };

    // Modos nativos suportados pelo monitor virtual DualWeb IDD (16:9 e 16:10 para Chromebooks)
    constexpr TargetMode SupportedModes[] = {
        { 1280,  720, 30 },
        { 1280,  720, 60 },
        { 1366,  768, 60 },
        { 1600,  900, 60 },
        { 1920, 1080, 30 },
        { 1920, 1080, 60 },
        { 1920, 1200, 60 }
    };

    constexpr const wchar_t* ControlPipeName = L"\\\\.\\pipe\\DualWebIddControl";

    struct AdapterContext
    {
        IDDCX_ADAPTER AdapterObject;
        IDDCX_MONITOR ActiveMonitor;
        bool IsMonitorAttached;
        HANDLE ControlPipeThread;
        volatile LONG StopRequested;
    };

    WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(AdapterContext, GetAdapterContext);

    EVT_WDF_DRIVER_DEVICE_ADD DualWebEvtDeviceAdd;
    EVT_IDD_CX_ADAPTER_INIT_FINISHED DualWebEvtAdapterInitFinished;
    EVT_IDD_CX_ADAPTER_COMMIT_MODES DualWebEvtAdapterCommitModes;
    EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION DualWebEvtParseMonitorDescription;
    EVT_IDD_CX_MONITOR_GET_DEFAULT_DESCRIPTION_MODES DualWebEvtMonitorGetDefaultModes;
    EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES DualWebEvtMonitorQueryTargetModes;
    EVT_IDD_CX_MONITOR_ASSIGN_SWAPCHAIN DualWebEvtMonitorAssignSwapChain;
    EVT_IDD_CX_MONITOR_UNASSIGN_SWAPCHAIN DualWebEvtMonitorUnassignSwapChain;
}
