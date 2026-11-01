FROM ubuntu:22.04

ENV DEBIAN_FRONTEND=noninteractive
ENV LANG C.UTF-8
ENV LC_ALL C.UTF-8

RUN apt-get --yes update \
  && apt-get --yes install \
              python3-dev \
              python3-pip \
              virtualenv \
              wget \
              git \
              libjpeg-dev \
              vim \
              xterm \
              nginx \
              iputils-ping \
              net-tools

COPY requirements.txt requirements.txt
RUN python3 -m pip install -r requirements.txt 

# abr_server is a folder of the DataManager repository. Its branch is unified
# until that is merged into main.
RUN git clone --depth 1 --branch unified --filter=blob:none --sparse \
        https://github.com/GregAbram/DataManager.git /tmp/DataManager && \
    git -C /tmp/DataManager sparse-checkout set abr_server && \
    mv /tmp/DataManager/abr_server /usr/local/abr_server && \
    rm -rf /tmp/DataManager

WORKDIR /usr/local/abr_server
ENTRYPOINT ["./start.sh"]

