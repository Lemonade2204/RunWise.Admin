# RunWise Admin: container for hosting (Render, Koyeb, Railway, Cloud Run...).
# The Supabase secret key is NOT in the image: set the environment variable
#   Supabase__SecretKey = sb_secret_...
# in the host's dashboard.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore from the .csproj alone (cached between builds). Needs RequiresAspNetWebAssets=true
# in the .csproj, or blazor.web.js is left out and every page is blank.
COPY RunWise.Admin/RunWise.Admin.csproj RunWise.Admin/
RUN dotnet restore RunWise.Admin/RunWise.Admin.csproj
COPY RunWise.Admin/ RunWise.Admin/
RUN dotnet publish RunWise.Admin/RunWise.Admin.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
# fontconfig for the PDF report (QuestPDF / Skia)
RUN apt-get update && apt-get install -y --no-install-recommends libfontconfig1 && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
# Hosts tell the app which port to use in $PORT (Render: 10000); 8080 otherwise
ENV PORT=8080
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "ASPNETCORE_HTTP_PORTS=$PORT exec dotnet RunWise.Admin.dll"]
