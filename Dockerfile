FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
ARG SERVICE=Api
RUN dotnet publish src/CloudSwitch.${SERVICE}/CloudSwitch.${SERVICE}.csproj -c Release -o /app --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet"]
CMD ["CloudSwitch.Api.dll"]
