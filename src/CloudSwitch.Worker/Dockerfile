FROM hashicorp/terraform:1.13.5 AS terraform

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY CloudSwitch.sln global.json ./
COPY src/CloudSwitch.Contracts src/CloudSwitch.Contracts/
COPY src/CloudSwitch.Persistence src/CloudSwitch.Persistence/
COPY src/CloudSwitch.Worker src/CloudSwitch.Worker/
RUN dotnet restore src/CloudSwitch.Worker/CloudSwitch.Worker.csproj
RUN dotnet publish src/CloudSwitch.Worker/CloudSwitch.Worker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
COPY --from=terraform /bin/terraform /usr/local/bin/terraform
ENV ASPNETCORE_URLS=http://0.0.0.0:80
EXPOSE 80
ENTRYPOINT ["dotnet", "CloudSwitch.Worker.dll"]
