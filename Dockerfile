# ABOUTME: Builds CARP and runs it as an unprivileged user.
# ABOUTME: Listens on port 5050 on every interface; publish it, or put cloudflared beside it with compose.yaml.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Carp.csproj .
RUN dotnet restore Carp.csproj
COPY . .
RUN dotnet publish Carp.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# appsettings.json listens on localhost only, which nothing outside the container can reach.
ENV URLS=http://+:5050
ENV DOTNET_EnableDiagnostics=0
EXPOSE 5050
USER $APP_UID
ENTRYPOINT ["dotnet", "Carp.dll"]
