FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Relay.csproj .
RUN dotnet restore Relay.csproj
COPY . .
RUN dotnet publish Relay.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:8.0
WORKDIR /app
COPY --from=build /app .
ENV VERA_RELAY_BIND=0.0.0.0:5000
ENV VERA_RELAY_KEY_FILE=/etc/vera20k/relay-ticket-key
EXPOSE 5000/udp
ENTRYPOINT ["dotnet", "Relay.dll"]
