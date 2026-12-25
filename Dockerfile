# StreamISO's player: libVLC with no window, streamed over WebRTC by the player itself (player/src).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/StreamIso.Player.csproj ./
RUN dotnet restore -r linux-x64
COPY src/ ./
RUN dotnet publish -c Release -r linux-x64 --self-contained --no-restore -o /out -p:DebugType=none

# Java for Blu-ray menus (BD-J, run by libbluray). Java 11 on purpose: with Java 21/25, libbluray 1.3.4 stops at
# the disc's BD-Live check, before the menu.
FROM eclipse-temurin:11-jre AS java

# Debian 13: libVLC 3.0 with libdvdnav and libbluray, ffmpeg with x264.
FROM debian:trixie-slim
RUN set -eux; \
    apt-get update; \
    # libbluray-bin: bd_list_titles, which tells the catalog a Blu-ray's audio and subtitle languages
    apt-get install -y --no-install-recommends libvlc5 vlc-plugin-base ffmpeg libbluray-bin ca-certificates; \
    # The BD-J module is two .jar files; installing the package would also pull Debian's Java 21.
    cd /tmp; \
    apt-get download libbluray-bdj; \
    dpkg-deb -x libbluray-bdj_*.deb /; \
    rm libbluray-bdj_*.deb; \
    ls /usr/share/java/libbluray-j2se-*.jar; \
    rm -rf /var/lib/apt/lists/*; \
    # The sound goes to memory as PCM: no S/PDIF passthrough (it would hand over AC3 undecoded).
    rm -f /usr/lib/x86_64-linux-gnu/vlc/plugins/codec/libspdif_plugin.so
COPY --from=java /opt/java/openjdk /opt/java
# libbluray looks for Java here
ENV JAVA_HOME=/opt/java
RUN /opt/java/bin/java -version

COPY --from=build /out /app
COPY www /app/www
# The folders the compose file mounts, there also without it: the player writes its passwords to /info
RUN mkdir -p /info /hls /state
WORKDIR /app
EXPOSE 8080 4212
ENTRYPOINT ["/app/streamiso-player"]
