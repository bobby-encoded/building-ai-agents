FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY csharp/Capstone.csproj ./
RUN dotnet restore Capstone.csproj
COPY csharp/*.cs ./
RUN dotnet publish Capstone.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /out ./
COPY data /app/data
RUN useradd --create-home --uid 10001 desk && mkdir -p /app/state && chown desk /app/state
USER desk
ENV DESK_REQUIRE_TOKEN=1 DESK_DB=/app/state/desk.sqlite3 ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Capstone.dll"]
