# Build context: repository root.  docker build -f src/Compass.Api/Dockerfile -t compass .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/Compass.Api/Compass.Api.csproj src/Compass.Api/
RUN dotnet restore src/Compass.Api/Compass.Api.csproj
COPY src/ src/
RUN dotnet publish src/Compass.Api/Compass.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir -p /data && chown app /data
ENV ASPNETCORE_URLS=http://+:8080 \
    Compass__DataDirectory=/data
VOLUME /data
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "Compass.Api.dll"]
