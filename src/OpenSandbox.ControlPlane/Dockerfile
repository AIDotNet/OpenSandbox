ARG DOTNET_VERSION=11.0

FROM node:22-alpine AS web-build
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG DOTNET_VERSION
WORKDIR /src
COPY . .
RUN dotnet publish src/OpenSandbox.ControlPlane/OpenSandbox.ControlPlane.csproj -c Release -f net${DOTNET_VERSION} -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS final
WORKDIR /app
COPY --from=build /app/publish .
COPY --from=web-build /src/web/dist ./wwwroot
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "OpenSandbox.ControlPlane.dll"]
