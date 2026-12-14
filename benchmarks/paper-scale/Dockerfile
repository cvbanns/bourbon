FROM ubuntu:24.04
RUN apt-get update \
    && apt-get install --no-install-recommends -y bash ca-certificates cmake g++ git ninja-build util-linux \
    && apt-get clean
WORKDIR /source
ENTRYPOINT ["bash", "/source/run.sh"]
