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
- Visual C++ runtime: Visual Studio family mark from Devicon: https://github.com/devicons/devicon/blob/master/icons/visualstudio/visualstudio-original.svg
- .NET Desktop Runtime: .NET mark from Devicon: https://github.com/devicons/devicon/blob/master/icons/dotnetcore/dotnetcore-original.svg
- OpenAL: OpenAL mark from Devicon: https://github.com/devicons/devicon/blob/master/icons/openal/openal-original.svg
- NVIDIA PhysX: PhysX wordmark from Academy Software Foundation's hosted logo collection: https://github.com/AcademySoftwareFoundation/aswf-landscape/blob/12334e095679bc6af43a25e9fe9240e11e71d5ba/hosted_logos/physx.svg

These are vector path representations of the source marks, rendered locally by WPF; no icon is downloaded at runtime.

- Visual C++ Redistributable cards: C++ symbol from the Devicon C++ mark (used as a neutral C++ runtime identifier, not the Visual Studio IDE logo): https://github.com/devicons/devicon/blob/master/icons/cplusplus/cplusplus-original.svg
