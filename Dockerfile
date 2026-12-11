# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY SlotBook.slnx ./
COPY src/SlotBook.Core/SlotBook.Core.csproj src/SlotBook.Core/
COPY src/SlotBook.Api/SlotBook.Api.csproj src/SlotBook.Api/
RUN dotnet restore src/SlotBook.Api/SlotBook.Api.csproj
COPY src/ src/
RUN dotnet publish src/SlotBook.Api/SlotBook.Api.csproj -c Release -o /app --no-restore

# ---- run ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0
# Time zone data, so America/Edmonton etc. resolve.
RUN apt-get update && apt-get install -y --no-install-recommends tzdata && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
# Hosts like Render pass the port in $PORT; default to 8080.
CMD ["sh", "-c", "ASPNETCORE_URLS=http://+:${PORT:-8080} exec dotnet SlotBook.Api.dll"]
