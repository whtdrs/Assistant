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

Discord, Spotify, and Steam use the current official brand-mark paths from Simple Icons:
- https://github.com/simple-icons/simple-icons/blob/develop/icons/discord.svg
- https://github.com/simple-icons/simple-icons/blob/develop/icons/spotify.svg
- https://github.com/simple-icons/simple-icons/blob/develop/icons/steam.svg

All assets are bundled locally; the catalog does not load icons from the network at runtime.

## Runtime library icon sources

- DirectX mark: https://github.com/Sopze92/Sopze92/blob/main/assets/ln/DirectX.svg
- Visual C++ Redistributable: neutral `VC++` text badge. No separate official Redistributable logo was found; the Visual Studio IDE logo is intentionally not used.
- .NET Desktop Runtime: official .NET brand mark from Microsoft's dotnet/brand repository: https://github.com/dotnet/brand/blob/main/logo/dotnet-logo.svg
- OpenAL: OpenAL wordmark and microphone mark from Devicon's OpenAL icon asset: https://github.com/devicons/devicon/blob/master/icons/openal/openal-original.svg
- NVIDIA PhysX: PhysX by NVIDIA wordmark from Academy Software Foundation's hosted logo collection: https://github.com/AcademySoftwareFoundation/aswf-landscape/blob/12334e095679bc6af43a25e9fe9240e11e71d5ba/hosted_logos/physx.svg

These are vector path representations of the source marks, rendered locally by WPF; no icon is downloaded at runtime.

- DirectX End-User Runtime: neutral `DX` text badge; no unverified third-party mark is presented as an official Microsoft logo.
