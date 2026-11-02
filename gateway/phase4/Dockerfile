# phase4 DBNAlliance AS4 gateway with the Compass bridge.
# Builds phase4-dbnalliance-server-webapp from the phase4 sources, adds the two Compass classes and runs
# the WAR in Tomcat. Build context: this folder (gateway/phase4).

FROM maven:3.9-eclipse-temurin-21 AS build
ARG PHASE4_TAG=phase4-parent-pom-4.8.4
RUN apt-get update && apt-get install -y --no-install-recommends git && rm -rf /var/lib/apt/lists/*
RUN git clone --depth 1 --branch ${PHASE4_TAG} https://github.com/phax/phase4.git /src
WORKDIR /src

ENV WEBAPP=phase4-dbnalliance-server-webapp
COPY src/main/java/com/compass/gateway/ ${WEBAPP}/src/main/java/com/compass/gateway/
COPY src/main/resources/META-INF/services/ ${WEBAPP}/src/main/resources/META-INF/services/
COPY application.properties ${WEBAPP}/src/main/resources/application.properties
COPY patch-web-xml.sh /tmp/patch-web-xml.sh
RUN sh /tmp/patch-web-xml.sh ${WEBAPP}/src/main/webapp/WEB-INF/web.xml
RUN mvn -B -q -pl ${WEBAPP} -am -DskipTests package

FROM tomcat:11.0-jdk21-temurin
RUN rm -rf /usr/local/tomcat/webapps/* && mkdir -p /var/phase4/data /var/phase4/dumps /keys
COPY --from=build /src/phase4-dbnalliance-server-webapp/target/*.war /usr/local/tomcat/webapps/ROOT.war
EXPOSE 8080
# AS4 endpoint:        http://<host>:8080/as4          (publish behind HTTPS on port 443)
# Compass send bridge: http://<host>:8080/compass/send (keep internal)
