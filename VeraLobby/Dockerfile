FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY VeraLobby.csproj .
RUN dotnet restore VeraLobby.csproj
COPY . .
RUN dotnet publish VeraLobby.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
RUN mkdir -p /var/lib/vera-lobby
COPY --from=build /app .
ENV VERA_ACCOUNTS_DB=/var/lib/vera-lobby/accounts.db
ENV VERA_BIND=0.0.0.0:8790
EXPOSE 8790
ENTRYPOINT ["dotnet", "VeraLobby.dll"]
