FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src
COPY src/CloudHub/CloudHub.csproj src/CloudHub/
RUN dotnet restore src/CloudHub/CloudHub.csproj
COPY src/CloudHub/ src/CloudHub/
RUN dotnet publish src/CloudHub/CloudHub.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime
WORKDIR /app
RUN apk add --no-cache tzdata icu-libs
ENV TZ=Asia/Shanghai \
    ASPNETCORE_URLS=http://+:8080 \
    CLOUDHUB_DATA_DIR=/app/data \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
COPY --from=build /app/publish .
VOLUME ["/app/data"]
EXPOSE 8080
ENTRYPOINT ["dotnet", "CloudHub.dll"]
