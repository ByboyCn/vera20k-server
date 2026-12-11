FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Gateway.csproj .
RUN dotnet restore Gateway.csproj
COPY . .
RUN dotnet publish Gateway.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
ENV VERA_BIND=0.0.0.0:8788
EXPOSE 8788
ENTRYPOINT ["dotnet", "Gateway.dll"]
