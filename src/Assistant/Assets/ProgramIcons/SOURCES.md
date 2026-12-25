# Program icon sources

The program catalog uses original application icon assets where the upstream project publishes them:

- 7-Zip: https://github.com/ip7z/7zip/blob/main/CPP/7zip/UI/FileManager/FM.ico
- ShareX: https://github.com/ShareX/ShareX/blob/develop/ShareX.HelpersLib/Resources/ShareX_Icon.ico
- Everything: https://github.com/voidtools/everything_shell_extension/blob/main/EverythingShell/res/Everything.ico
- VLC: https://github.com/videolan/vlc/blob/master/share/icons/vlc.ico
- OBS Studio: https://github.com/obsproject/obs-studio/blob/master/frontend/cmake/linux/icons/obs-logo-512.png
- Telegram Desktop: https://github.com/telegramdesktop/tdesktop/blob/dev/Telegram/Resources/art/icon256.png
- GitHub Desktop: https://github.com/desktop/desktop/blob/development/app/static/logos/prod/icon-logo.ico
- Visual Studio Code: https://github.com/microsoft/vscode/blob/main/resources/win32/code.ico

Discord, Spotify, and Steam use current brand-mark paths from Simple Icons:
- https://github.com/simple-icons/simple-icons/blob/develop/icons/discord.svg
- https://github.com/simple-icons/simple-icons/blob/develop/icons/spotify.svg
- https://github.com/simple-icons/simple-icons/blob/develop/icons/steam.svg

All assets are bundled locally; the catalog does not load icons from the network at runtime.

## Runtime library marks and neutral labels

- DirectX End-User Runtime: neutral `DX` text badge. It is an abbreviation, not presented as an official Microsoft logo.
- Visual C++ Redistributable: neutral `VC++` text badge. No separate official Redistributable logo was found; the Visual Studio IDE logo and generic C++ language logo are not used.
- .NET Desktop Runtime: official .NET brand mark from Microsoft's dotnet/brand repository: https://github.com/dotnet/brand/blob/main/logo/dotnet-logo.svg
- OpenAL: neutral `OpenAL` text badge. The historical microphone wordmark appears in legacy material, but I could not verify an authoritative current asset from the project or trademark owner, so it is not presented as an official icon.
- NVIDIA PhysX: PhysX by NVIDIA wordmark sourced from Academy Software Foundation's hosted logo collection: https://github.com/AcademySoftwareFoundation/aswf-landscape/blob/12334e095679bc6af43a25e9fe9240e11e71d5ba/hosted_logos/physx.svg

Vector paths are embedded in the package catalog and rendered locally by WPF. No logo is downloaded at runtime.


## Additional library package manifests

The following package identifiers were checked against the community WinGet manifest repository:

- Visual C++ 2005 x86: https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/VCRedist/2005
- Visual C++ 2005 x64: https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/VCRedist/2005
- .NET Desktop Runtime 9: https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/DotNet/DesktopRuntime/9
- .NET Desktop Runtime 6: https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/DotNet/DesktopRuntime/6
- Edge WebView2 Runtime: https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/EdgeWebView2Runtime
- Windows App Runtime 1.8: https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/WindowsAppRuntime/1.8
- Microsoft VCLibs Desktop 14: https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/VCLibs/Desktop/14
- Eclipse Temurin JRE 21: https://github.com/microsoft/winget-pkgs/tree/master/manifests/e/EclipseAdoptium/Temurin/21/JRE

The .NET 6 and .NET 9 entries are explicitly marked as out-of-support compatibility runtimes; they are not recommended for new applications.

- .NET Desktop Runtime 11: official .NET WinGet package identifier documented by Microsoft: https://learn.microsoft.com/en-us/dotnet/core/install/windows

.NET support status reference (Microsoft): https://learn.microsoft.com/en-us/dotnet/articles/core/versions/lts-current

- Microsoft XNA Framework Redistributable 4.0 Refresh: WinGet package identifier `Microsoft.XNARedist`; package download shown in the WinGet package issue: https://github.com/microsoft/winget-pkgs/issues/85901

- Project Aurora: https://github.com/Aurora-RGB/Aurora/blob/master/Project-Aurora/Project-Aurora/Resources/aurora_icon.ico
- OpenRGB: https://github.com/CalcProgrammer1/OpenRGB/blob/master/qt/OpenRGB.ico

## Logitech G HUB and CORSAIR iCUE

- Logitech G HUB icon: `logitech-g-hub.png`, from the CarePackage software icon collection. The artwork matches the G HUB executable icon shown alongside the extracted `lghub.exe` product metadata in the VulnDetect app record: https://vulndetect.org/topic/1826/added-logitech-g-hub-app-request
- CORSAIR iCUE icon: `corsair-icue.png`, from the CarePackage software icon collection. The artwork matches the iCUE application mark shown by Softpedia: https://windows-cdn.softpedia.com/screenshots/ico/Corsair-Utility-Engine.png and CORSAIR's official iCUE release notes: https://assets.corsair.com/image/upload/v1701805636/Driver%20Release%20Notes/CORSAIR_iCUE_Software_Release_Notes_v5.9.pdf
- Source icon collection: https://github.com/depthbomb/CarePackage/tree/9a9d7fd3d757c7eeb0df65ad431265071fd8438b/resources/images/software

## Logitech Options+

- Icon: `logi-options-plus.png`, sourced from the Chocolatey community package icon repository: https://github.com/virtualex-itv/chocolatey-packages/blob/6e0ab2474d0021afcfdc4ae12e4561efc3cd54e8/icons/logioptionsplus.png
- The icon visually matches the Logi Options+ application icon shown with the extracted `logioptionsplus.exe` product metadata in this application record: https://vulndetect.org/topic/2591/added-logitech-options-replace-logitech-options-for-new-hardware

## Razer Synapse 4

- Icon: `razer-synapse-4.png`, from the Razer Synapse 4 logo asset distributed with the Chocolatey community package: https://github.com/Zoullx/chocolatey-packages/blob/d1cfdf77e62b8901cc3fc9e768d8ff8d1aa9f1d5/razer-synapse-4/razer-synapse-4.png
- Razer's own installer requests the Synapse product logo from its official asset host: https://manifest-assets.razersynapse.com/Synapse/logo.png

## ROCCAT Swarm

- Icon: `roccat-swarm.png`, from the ROCCAT Swarm package icon resource hosted in the Cossey storage repository: https://github.com/Cossey/storage/blob/b42db7c4f60ee86ff3e7e43bb3dc43e526bc3dcc/images/logos/roccatswarm.png
- Cross-check: the same blue five-hexagon artwork is used as the ROCCAT Swarm application logo in the software listing: https://downloaden.de/downloads/roccat-swarm/

## HyperX NGENUITY

- Icon: `hyperx-ngenuity.png`, the NGENUITY mark from the public icon asset collection: https://github.com/daltonmenezes/assets/blob/master/images/icons/ngenuity.png
- Cross-check: the same circular N mark with the NGENUITY wordmark is shown in HyperX software documentation: https://hyperx.com/pages/ngenuity and in the HyperX RGB lighting guide.
- Shared by NGENUITY and NGENUITY Legacy because both Windows versions use the same NGENUITY identity.

## Logitech Onboard Memory Manager and Logitech Gaming Software

- Onboard Memory Manager reuses `logitech-ghub.png`: the utility screenshot shows the same black circular Logitech G mark. Screenshot reference: https://study-melody.tistory.com/98. Logitech's official support page confirms the OMM product and current Windows support: https://support.logi.com/hc/en-us/articles/30988271291415-Onboard-Memory-Manager
- Logitech Gaming Software icon: `logitech-lgs.jpg`, from the Chocolatey package icon resource: https://github.com/angryhussord/choco_logitechgaming/blob/9a25aa38053916bdf36b19536acafb8e0b8c5907/lgs-icon.jpg
- Logitech's LGS guide documents the Logitech G application icon and interface: https://www.logitech.com/assets/51813/19/lgs-guide.pdf

## SteelSeries GG

- Icon: `steelseries-gg.png`, from the SteelSeries Engine/GG Chocolatey package icon resource: https://github.com/chtof/chocolatey-packages/blob/master/automatic/steelseries-engine/steelseries-engine.png
- Cross-check: SteelSeries' own support screenshot shows the same target-shaped GG application mark: https://support.steelseries.com/hc/en-us/articles/40574441562765-Restart-Guide-GG-Software
