# Third party notices

CrossParty is built on top of a handful of open source libraries, pulled in as NuGet packages when you build the project. None of their source code is copied into this repository, but if you redistribute a compiled build you are also redistributing them, so their licenses apply to that build.

SIPSorcery and SIPSorceryMedia.Abstractions provide the WebRTC stack (ICE, DTLS, SRTP and RTP handling). They are distributed under the BSD 3-Clause License with an additional condition added by the SIPSorcery authors. Please read it at https://github.com/sipsorcery-org/sipsorcery/blob/master/LICENSE.md before redistributing a build.

Concentus is a managed port of the Opus codec, used to encode and decode voice chat and share audio. It is covered by the BSD 3-Clause License inherited from libopus, see https://github.com/lostromb/concentus.

NAudio (the NAudio.Core, NAudio.Wasapi and NAudio.WinMM packages) handles audio capture and playback on Windows. It is released under the MIT License, see https://github.com/naudio/NAudio.

Microsoft.Web.WebView2 hosts the Sony sign-in page inside the app. It is provided by Microsoft under its own license terms, which are included with the NuGet package and available at https://www.nuget.org/packages/Microsoft.Web.WebView2.

Microsoft.Extensions.Logging.Console is used only by the developer command line tool. It is released by the .NET Foundation under the MIT License, see https://github.com/dotnet/runtime.

FFmpeg is not bundled. The app starts an `ffmpeg` executable that you install yourself and talks to it through a pipe to decode H.264 video. FFmpeg is licensed under the LGPL or GPL depending on how your copy was built, see https://ffmpeg.org/legal.html. If you decide to ship an FFmpeg binary alongside CrossParty, make sure you follow the terms of the build you include.
