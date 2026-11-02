#!/bin/sh
# Adds the Compass send servlet to phase4-dbnalliance-server-webapp's web.xml (idempotent).
set -e
WEBXML="$1"
grep -q CompassSendServlet "$WEBXML" && exit 0
sed -i 's#</web-app>#  <servlet>\n    <servlet-name>CompassSendServlet</servlet-name>\n    <servlet-class>com.compass.gateway.CompassSendServlet</servlet-class>\n  </servlet>\n  <servlet-mapping>\n    <servlet-name>CompassSendServlet</servlet-name>\n    <url-pattern>/compass/send</url-pattern>\n  </servlet-mapping>\n</web-app>#' "$WEBXML"
