# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY src/PixelEdge.Core/PixelEdge.Core.csproj src/PixelEdge.Core/
COPY src/PixelEdge.Server/PixelEdge.Server.csproj src/PixelEdge.Server/
RUN dotnet restore src/PixelEdge.Server/PixelEdge.Server.csproj
COPY src/PixelEdge.Core/ src/PixelEdge.Core/
COPY src/PixelEdge.Server/ src/PixelEdge.Server/
RUN dotnet publish src/PixelEdge.Server/PixelEdge.Server.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# Debian with glibc, which the native libvips package needs. It brings its own copies of the image libraries.
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir /data && chown app:app /data
VOLUME /data
USER app
ENV PixelEdge__Store=/data PixelEdge__ListenUrl=http://0.0.0.0:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "PixelEdge.Server.dll"]
