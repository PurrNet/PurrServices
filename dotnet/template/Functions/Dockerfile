# Build from the repository root: docker build -f Functions/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Assets/Shared Assets/Shared
COPY Functions Functions
RUN dotnet publish Functions/Functions.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080
# Runs as the image's non-root user.
USER app
ENTRYPOINT ["dotnet", "Functions.dll"]
