FROM python:3.8-slim

LABEL maintainer="gda@tacc.utexas.edu"
LABEL version="0.1"
LABEL description="SculptingVis app"

ARG DEBIAN_FRONTEND=noninteractive

RUN apt update && apt-get install -y vim

COPY ./requirements.txt requirements.txt
RUN python3.8 -m pip install -r requirements.txt

EXPOSE 8000
CMD /bin/bash
