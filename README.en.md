# Mestre Download Manager (MDM)

[Português](README.md)

A download manager for Windows 10 and 11 in the classic style: it splits files into several connections, pauses and resumes, and picks up downloads and videos straight from the browser. Written in C# (.NET 10, WPF), with an extension for Edge, Chrome, Brave, Opera and Vivaldi.

**[Download the latest version](https://github.com/MestreTM/downloadmanager-mtm/releases/latest)**

## Install

1. Download `MDM-Setup-x.y.z.exe` from the page above and run it. No administrator rights or .NET installation needed.
2. In the program, click **Browser** and follow the four steps to connect the extension.

The installer has no paid digital signature, so Windows may show "Windows protected your PC". In that case, click **More info** and then **Run anyway**. The SHA-256 of each file is shown on the release page.

## Features

- Up to 32 connections per file with dynamic splitting; resumes even after closing the program or a dropped connection.
- Takes over browser downloads using your session (cookies), adds a button over videos with the qualities of each one, and can download all links on a page.
- HTTP, HTTPS, FTP/FTPS and HLS video (`.m3u8`), with a choice of quality.
- Drag completed downloads to a folder or a program.
- Accounts: user name and password (HTTP/FTP) or sign-in on the site's own page.
- Themes, optional temporary folder, queues, scheduler, speed limit, categories, proxy, batch downloads.
- Automatic updates, using only this repository's Releases.
- In English, Portuguese, Spanish, French, German, Italian, Russian, Simplified Chinese, Japanese and Korean, following the Windows language.

## Known limits

- Does not download DRM-protected videos, live streams or YouTube.
- Downloads started by a form (POST) and private windows stay in the browser.
- Firefox is not supported.

Only download content you have the right to use.

## Privacy

The program does not collect or send usage data. Apart from the downloads you request and the sites you sign in to, it only talks to GitHub, for updates. Your data stays in `%LOCALAPPDATA%\MestreDownloadManager`, with passwords and cookies encrypted by Windows (DPAPI).

Development notes are in the [Portuguese README](README.md#para-desenvolver).

## License

[GNU GPL v3](LICENSE). You may use, study, modify and distribute it. Anyone distributing a modified version must publish its source code under the same license.
