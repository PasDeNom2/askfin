FROM jellyfin/jellyfin:12.4 AS jf-refs

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS builder
WORKDIR /src

COPY --from=jf-refs /jellyfin/ /jellyfin-refs/
COPY . .

RUN dotnet build Jellyfin.Plugin.AskFin.csproj -c Release -o /out /p:JellyfinRefDir=/jellyfin-refs

FROM scratch AS export
COPY --from=builder /out/Jellyfin.Plugin.AskFin.dll /AskFin_0.2.0.0/Jellyfin.Plugin.AskFin.dll
COPY meta.json /AskFin_0.2.0.0/meta.json
COPY Images/thumb.png /AskFin_0.2.0.0/thumb.png
