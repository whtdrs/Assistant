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
- OpenAL: legacy OpenAL wordmark/microphone mark sourced from Devicon: https://github.com/devicons/devicon/blob/master/icons/openal/openal-original.svg. The OpenAL site confirms the project identity, but does not publish this artwork as a current brand download: https://openal.org/
- NVIDIA PhysX: PhysX by NVIDIA wordmark sourced from Academy Software Foundation's hosted logo collection: https://github.com/AcademySoftwareFoundation/aswf-landscape/blob/12334e095679bc6af43a25e9fe9240e11e71d5ba/hosted_logos/physx.svg

Vector paths are embedded in the package catalog and rendered locally by WPF. No logo is downloaded at runtime.
