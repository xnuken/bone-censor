# Self-hosted BoneCensor relay, one static binary. See README.md.
FROM rust:1-alpine AS build
WORKDIR /src
COPY Cargo.toml Cargo.lock ./
COPY src src
RUN cargo build --release --locked && mkdir /data

FROM scratch
COPY --from=build /src/target/release/bonecensor-relay /relay
# The same user as the old Node image, so an existing relay-data volume keeps working.
COPY --from=build --chown=1000:1000 /data /data
USER 1000:1000
ENV PORT=8080 DATA_DIR=/data
EXPOSE 8080
VOLUME /data
ENTRYPOINT ["/relay"]
