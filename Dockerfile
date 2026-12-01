# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Drtui.csproj ./
RUN dotnet restore Drtui.csproj

COPY . .
RUN dotnet publish Drtui.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
LABEL org.opencontainers.image.source="https://github.com/ulterik/drtui" \
      org.opencontainers.image.description="Pilot-light disaster recovery CLI and TUI for preparing, validating, and rehearsing recovery plans." \
      org.opencontainers.image.title="drtui"

WORKDIR /work
COPY --from=build /app/publish /app

USER app
ENTRYPOINT ["dotnet", "/app/Drtui.dll"]
