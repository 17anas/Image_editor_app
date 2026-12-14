# Safelight (C# / WinForms, .NET 8)

Build & run (Windows, .NET 8 SDK):

    dotnet run -c Release
    dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true

Licenses: the HMAC format matches safelight_pro.py, so `python safelight_pro.py keygen me@x.com pro 365`
creates keys this app accepts. Set the same SAFELIGHT_SECRET on both sides (environment variable),
or change the default in Engine.cs. Never ship your real secret inside the client: verify keys on a server.
