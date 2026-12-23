# syntax=docker/dockerfile:1
# Builds the Taylor OS web dashboard (src/os-web). See README.md for running it with Docker and Authelia.

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Build.targets ./
COPY src/os-web/os-web.csproj src/os-web/
COPY src/TayOs.AI/TayOs.AI.csproj src/TayOs.AI/
COPY src/TayOs.Agents/TayOs.Agents.csproj src/TayOs.Agents/
COPY src/TayOs.Calendar/TayOs.Calendar.csproj src/TayOs.Calendar/
COPY src/TayOs.Core/TayOs.Core.csproj src/TayOs.Core/
COPY src/TayOs.Data/TayOs.Data.csproj src/TayOs.Data/
COPY src/TayOs.Data.Postgres/TayOs.Data.Postgres.csproj src/TayOs.Data.Postgres/
COPY src/TayOs.Google/TayOs.Google.csproj src/TayOs.Google/
COPY src/TayOs.Jobs/TayOs.Jobs.csproj src/TayOs.Jobs/
COPY src/TayOs.Mail/TayOs.Mail.csproj src/TayOs.Mail/
COPY src/TayOs.Microsoft/TayOs.Microsoft.csproj src/TayOs.Microsoft/
COPY src/TayOs.News/TayOs.News.csproj src/TayOs.News/
COPY src/TayOs.News.Rss/TayOs.News.Rss.csproj src/TayOs.News.Rss/
COPY src/TayOs.Panes/TayOs.Panes.csproj src/TayOs.Panes/
COPY src/TayOs.Plugins/TayOs.Plugins.csproj src/TayOs.Plugins/
COPY src/TayOs.ServiceDefaults/TayOs.ServiceDefaults.csproj src/TayOs.ServiceDefaults/
COPY src/TayOs.Today/TayOs.Today.csproj src/TayOs.Today/
COPY src/TayOs.Weather/TayOs.Weather.csproj src/TayOs.Weather/
COPY src/TayOs.Weather.Noaa/TayOs.Weather.Noaa.csproj src/TayOs.Weather.Noaa/
COPY src/TayOs.Weather.OpenMeteo/TayOs.Weather.OpenMeteo.csproj src/TayOs.Weather.OpenMeteo/
RUN dotnet restore src/os-web/os-web.csproj
COPY src/os-web/ src/os-web/
COPY src/TayOs.AI/ src/TayOs.AI/
COPY src/TayOs.Agents/ src/TayOs.Agents/
COPY src/TayOs.Calendar/ src/TayOs.Calendar/
COPY src/TayOs.Core/ src/TayOs.Core/
COPY src/TayOs.Data/ src/TayOs.Data/
COPY src/TayOs.Data.Postgres/ src/TayOs.Data.Postgres/
COPY src/TayOs.Google/ src/TayOs.Google/
COPY src/TayOs.Jobs/ src/TayOs.Jobs/
COPY src/TayOs.Mail/ src/TayOs.Mail/
COPY src/TayOs.Microsoft/ src/TayOs.Microsoft/
COPY src/TayOs.News/ src/TayOs.News/
COPY src/TayOs.News.Rss/ src/TayOs.News.Rss/
COPY src/TayOs.Panes/ src/TayOs.Panes/
COPY src/TayOs.Plugins/ src/TayOs.Plugins/
COPY src/TayOs.ServiceDefaults/ src/TayOs.ServiceDefaults/
COPY src/TayOs.Today/ src/TayOs.Today/
COPY src/TayOs.Weather/ src/TayOs.Weather/
COPY src/TayOs.Weather.Noaa/ src/TayOs.Weather.Noaa/
COPY src/TayOs.Weather.OpenMeteo/ src/TayOs.Weather.OpenMeteo/
RUN dotnet publish src/os-web/os-web.csproj --no-restore -c Release -o /app -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "TayOs.dll"]
