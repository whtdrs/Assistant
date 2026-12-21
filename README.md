# Assistant

Assistant is a Windows desktop application built with C# and WPF. It combines account access, PC information, hardware and resource monitoring, process management, and Windows configuration tools in a unified dark interface.

## Features

- Login and registration with Supabase authentication.
- Home dashboard with live CPU, GPU, RAM, and storage monitoring.
- Hardware and PC information, including PCI devices and device status.
- Windows settings and maintenance tools, including Explorer, personalization, Windows Update, system recovery, and optional Windows components.
- UWP application management for the current Windows user.
- Process management with protected-process safeguards.

Some Windows operations require administrator privileges and may require a restart. The application reads settings back from Windows where supported; hardware enumeration and system configuration behavior can vary by Windows version and device.

## Requirements

- Windows 10 or Windows 11
- .NET 10 SDK
- Windows Desktop Runtime 10

## Build

Run from the repository root in PowerShell:

```powershell
dotnet build .\src\Assistant\Assistant.csproj --configuration Release
```

## License

Assistant is licensed under the **GNU General Public License v3.0 only**. See [LICENSE](LICENSE) for the full license text.
