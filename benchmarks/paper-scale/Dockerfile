FROM ubuntu:24.04
RUN apt-get update \
    && apt-get install --no-install-recommends -y bash ca-certificates cmake curl g++ git ninja-build python3 util-linux zstd \
    && apt-get clean
WORKDIR /source
ENTRYPOINT ["bash", "/source/run.sh"]
