# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY JobSwipe.Api.csproj ./
# ReadyToRun: a free-tier instance that went to sleep wakes up faster.
RUN dotnet restore --use-current-runtime -p:PublishReadyToRun=true
COPY . .
RUN dotnet publish -c Release -o /app --no-restore --use-current-runtime --self-contained false -p:PublishReadyToRun=true

# Runtime stage. Chiseled: no shell or package manager, a smaller image, and a non-root user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /app .
# All secrets come from environment variables set in the Render dashboard (see README).
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "JobSwipe.Api.dll"]
