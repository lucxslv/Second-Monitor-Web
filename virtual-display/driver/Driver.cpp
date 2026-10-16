#include "Driver.h"
#include <string>
#include <cstring>
#include <sddl.h>

namespace SecondMonitor::Idd
{
    static NTSTATUS AttachVirtualMonitor(WDFDEVICE device)
    {
        auto* ctx = GetAdapterContext(device);
        if (ctx->IsMonitorAttached)
        {
            return STATUS_SUCCESS;
        }

        IDDCX_MONITOR_INFO monitorInfo = {};
        monitorInfo.Size = sizeof(monitorInfo);
        monitorInfo.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI;
        monitorInfo.ConnectorIndex = 0;
        monitorInfo.MonitorDescription.Size = sizeof(monitorInfo.MonitorDescription);
        monitorInfo.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
        monitorInfo.MonitorDescription.DataSize = 0;
        monitorInfo.MonitorDescription.pData = nullptr;

        IDARG_IN_MONITORCREATE createIn = {};
        createIn.ObjectAttributes = WDF_NO_OBJECT_ATTRIBUTES;
        createIn.pMonitorInfo = &monitorInfo;

        IDARG_OUT_MONITORCREATE createOut = {};
        NTSTATUS status = IddCxMonitorCreate(ctx->AdapterObject, &createIn, &createOut);
        if (!NT_SUCCESS(status))
        {
            return status;
        }

        IDARG_OUT_MONITORARRIVAL arrivalOut = {};
        status = IddCxMonitorArrival(createOut.MonitorObject, &arrivalOut);
        if (NT_SUCCESS(status))
        {
            ctx->ActiveMonitor = createOut.MonitorObject;
            ctx->IsMonitorAttached = true;
        }

        return status;
    }

    static NTSTATUS DetachVirtualMonitor(WDFDEVICE device)
    {
        auto* ctx = GetAdapterContext(device);
        if (!ctx->IsMonitorAttached || ctx->ActiveMonitor == nullptr)
        {
            return STATUS_SUCCESS;
        }

        NTSTATUS status = IddCxMonitorDeparture(ctx->ActiveMonitor);
        ctx->ActiveMonitor = nullptr;
        ctx->IsMonitorAttached = false;
        return status;
    }

    // Thread de controle IPC via Named Pipe (compatível com CustomIddPipeDriverAdapter no Agente C#)
    static DWORD WINAPI ControlPipeWorker(LPVOID lpParam)
    {
        auto device = static_cast<WDFDEVICE>(lpParam);
        auto* ctx = GetAdapterContext(device);

        SECURITY_ATTRIBUTES sa = {};
        sa.nLength = sizeof(sa);
        sa.bInheritHandle = FALSE;
        PSECURITY_DESCRIPTOR pSd = nullptr;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
                L"D:(A;;GRGW;;;AU)",
                SDDL_REVISION_1,
                &pSd,
                nullptr))
        {
            sa.lpSecurityDescriptor = pSd;
        }

        while (InterlockedCompareExchange(&ctx->StopRequested, 0, 0) == 0)
        {
            HANDLE hPipe = CreateNamedPipeW(
                ControlPipeName,
                PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                PIPE_UNLIMITED_INSTANCES,
                256,
                256,
                150,
                &sa);

            if (hPipe == INVALID_HANDLE_VALUE)
            {
                Sleep(250);
                continue;
            }

            BOOL connected = ConnectNamedPipe(hPipe, nullptr)
                ? TRUE
                : (GetLastError() == ERROR_PIPE_CONNECTED);

            if (connected)
            {
                char buffer[128] = {};
                DWORD bytesRead = 0;
                if (ReadFile(hPipe, buffer, sizeof(buffer) - 1, &bytesRead, nullptr) && bytesRead > 0)
                {
                    std::string cmd(buffer, bytesRead);
                    const char* reply = "OK:0\n";
                    if (cmd.rfind("PLUG", 0) == 0)
                    {
                        NTSTATUS status = AttachVirtualMonitor(device);
                        reply = NT_SUCCESS(status) ? "OK:0\n" : "ERR:1\n";
                    }
                    else if (cmd.rfind("UNPLUG", 0) == 0)
                    {
                        NTSTATUS status = DetachVirtualMonitor(device);
                        reply = NT_SUCCESS(status) ? "OK:0\n" : "ERR:1\n";
                    }
                    else if (cmd.rfind("PING", 0) == 0)
                    {
                        reply = "PONG\n";
                    }
                    else
                    {
                        reply = "ERR:2\n";
                    }

                    DWORD bytesWritten = 0;
                    WriteFile(hPipe, reply, static_cast<DWORD>(std::strlen(reply)), &bytesWritten, nullptr);
                    FlushFileBuffers(hPipe);
                }
            }

            DisconnectNamedPipe(hPipe);
            CloseHandle(hPipe);
        }

        if (pSd != nullptr)
        {
            LocalFree(pSd);
        }

        return 0;
    }
}
