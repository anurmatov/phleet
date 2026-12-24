FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Build settings and package versions shared by every project; restore needs both.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Fleet.Consultation/Fleet.Consultation.csproj src/Fleet.Consultation/
COPY src/Fleet.Contracts/Fleet.Contracts.csproj src/Fleet.Contracts/
COPY src/Fleet.Shared/Fleet.Shared.csproj src/Fleet.Shared/
COPY src/Fleet.Shared.Messaging/Fleet.Shared.Messaging.csproj src/Fleet.Shared.Messaging/
RUN dotnet restore src/Fleet.Consultation/Fleet.Consultation.csproj
COPY src/ src/
RUN dotnet publish src/Fleet.Consultation/Fleet.Consultation.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app

RUN apt-get update && apt-get install -y curl && rm -rf /var/lib/apt/lists/*

COPY --from=build /app .
COPY THIRD-PARTY-NOTICES.md /usr/share/doc/phleet/THIRD-PARTY-NOTICES.md

EXPOSE 3300

ENTRYPOINT ["dotnet", "Fleet.Consultation.dll"]
