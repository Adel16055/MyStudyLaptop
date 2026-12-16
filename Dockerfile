FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY MyStudyLaptop.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish --no-restore -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir -p /app-data/photos && chown app:app /app-data/photos
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "MyStudyLaptop.dll"]
