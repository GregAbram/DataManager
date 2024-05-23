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
              libjpeg-dev \
              vim \
              xterm

COPY requirements.txt requirements.txt
RUN python3 -m pip install -r requirements.txt 

RUN mkdir /usr/local/abr 
COPY . /usr/local/abr

## RUN cd /usr/local/abr && \
##   python3 manage.py collectstatic && \
##   python3 manage.py migrate

