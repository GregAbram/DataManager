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

RUN cd /usr/local && \
    git clone https://gitlab.tacc.utexas.edu/gda/abr_server.git

WORKDIR /usr/local/abr_server
ENTRYPOINT ["./start.sh"]

