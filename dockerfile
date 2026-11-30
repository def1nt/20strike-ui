FROM mcr.microsoft.com/dotnet/aspnet:10.0

WORKDIR /20strike-ui

COPY bin/Release/net10.0/publish ./
COPY Pages ./
COPY Shared ./

EXPOSE 7156/tcp
EXPOSE 5247/tcp

CMD dotnet 20strike-ui.dll