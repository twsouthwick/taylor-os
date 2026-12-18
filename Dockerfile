# syntax=docker/dockerfile:1
# Builds the Taylor OS web dashboard (src/os-web). See README.md for running it with Docker and Authelia.

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Build.targets ./
COPY src/os-web/os-web.csproj src/os-web/
COPY src/TayOs.Core/TayOs.Core.csproj src/TayOs.Core/
COPY src/TayOs.Data/TayOs.Data.csproj src/TayOs.Data/
COPY src/TayOs.Panes/TayOs.Panes.csproj src/TayOs.Panes/
COPY src/TayOs.Panes.Overview/TayOs.Panes.Overview.csproj src/TayOs.Panes.Overview/
COPY src/TayOs.Panes.Workstreams/TayOs.Panes.Workstreams.csproj src/TayOs.Panes.Workstreams/
COPY src/TayOs.Panes.Accounts/TayOs.Panes.Accounts.csproj src/TayOs.Panes.Accounts/
COPY src/TayOs.Panes.Mail/TayOs.Panes.Mail.csproj src/TayOs.Panes.Mail/
COPY src/TayOs.Panes.News/TayOs.Panes.News.csproj src/TayOs.Panes.News/
COPY src/TayOs.Panes.Messages/TayOs.Panes.Messages.csproj src/TayOs.Panes.Messages/
COPY src/TayOs.Panes.Today/TayOs.Panes.Today.csproj src/TayOs.Panes.Today/
RUN dotnet restore src/os-web/os-web.csproj
COPY src/os-web/ src/os-web/
COPY src/TayOs.Core/ src/TayOs.Core/
COPY src/TayOs.Data/ src/TayOs.Data/
COPY src/TayOs.Panes/ src/TayOs.Panes/
COPY src/TayOs.Panes.Overview/ src/TayOs.Panes.Overview/
COPY src/TayOs.Panes.Workstreams/ src/TayOs.Panes.Workstreams/
COPY src/TayOs.Panes.Accounts/ src/TayOs.Panes.Accounts/
COPY src/TayOs.Panes.Mail/ src/TayOs.Panes.Mail/
COPY src/TayOs.Panes.News/ src/TayOs.Panes.News/
COPY src/TayOs.Panes.Messages/ src/TayOs.Panes.Messages/
COPY src/TayOs.Panes.Today/ src/TayOs.Panes.Today/
RUN dotnet publish src/os-web/os-web.csproj --no-restore -c Release -o /app -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "TayOs.dll"]
