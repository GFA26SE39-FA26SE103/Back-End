FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY NuGet.Config Directory.Build.props global.json ./
COPY src/Supermarket.Api/Supermarket.Api.csproj src/Supermarket.Api/
COPY src/Supermarket.Application/Supermarket.Application.csproj src/Supermarket.Application/
COPY src/Supermarket.Domain/Supermarket.Domain.csproj src/Supermarket.Domain/
COPY src/Supermarket.Infrastructure/Supermarket.Infrastructure.csproj src/Supermarket.Infrastructure/
RUN dotnet restore src/Supermarket.Api/Supermarket.Api.csproj --configfile NuGet.Config
COPY src/ src/
COPY deploy/split-publish.sh deploy/split-publish.sh
RUN dotnet publish src/Supermarket.Api/Supermarket.Api.csproj -c Release --no-restore -o /app
RUN bash deploy/split-publish.sh /app /layers

FROM mcr.microsoft.com/dotnet/aspnet:10.0
USER root
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /layers/dependencies/ .
COPY --from=build /layers/application/ .
RUN mkdir -p /app/.local/keys /app/.local/videos /app/.local/floor-plans && chown -R $APP_UID:$APP_UID /app/.local
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Supermarket.Api.dll"]
