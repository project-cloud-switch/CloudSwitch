FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY CloudSwitch.sln global.json ./
COPY src/CloudSwitch.Contracts src/CloudSwitch.Contracts/
COPY src/CloudSwitch.Persistence src/CloudSwitch.Persistence/
COPY src/CloudSwitch.Api src/CloudSwitch.Api/
RUN dotnet restore src/CloudSwitch.Api/CloudSwitch.Api.csproj
RUN dotnet publish src/CloudSwitch.Api/CloudSwitch.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://0.0.0.0:80
EXPOSE 80
ENTRYPOINT ["dotnet", "CloudSwitch.Api.dll"]
