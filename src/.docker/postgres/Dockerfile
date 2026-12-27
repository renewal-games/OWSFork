FROM postgres:17.12-alpine3.24@sha256:b1a82bbd00d3a590fa07ae000cf6043af30b41589fe4d1bfc758239d5ea610d7

RUN mkdir -p /docker-entrypoint-initdb.d

COPY setup.sql /docker-entrypoint-initdb.d

EXPOSE 5432

