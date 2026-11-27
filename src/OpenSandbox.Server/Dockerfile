ARG DOTNET_VERSION=11.0

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG DOTNET_VERSION
WORKDIR /src
COPY . .
RUN dotnet publish src/OpenSandbox.Server/OpenSandbox.Server.csproj -c Release -f net${DOTNET_VERSION} -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "OpenSandbox.Server.dll"]
