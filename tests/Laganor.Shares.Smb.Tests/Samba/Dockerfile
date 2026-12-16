FROM alpine:3.22
RUN apk add --no-cache samba-server samba-common-tools
COPY entrypoint.sh /entrypoint.sh
RUN chmod 0755 /entrypoint.sh
EXPOSE 445
ENTRYPOINT ["/entrypoint.sh"]
