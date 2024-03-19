FROM ubuntu:20.04
ARG DEBIAN_FRONTEND=noninteractive
ENV TZ=US/Central

# LABEL maintainer="gda@tacc.utexas.edu"
# LABEL version="0.1"
# LABEL description="This is custom Docker Image for SculptingVis"

RUN apt-get update && apt-get install -y \
  openssh-server \
	python3 python3-pip python3-numpy python3-pymongo \
	wget dos2unix bzip2 wget vim curl sudo 

# python3-django python3-django-channels python3-pil 

RUN sed -i 's/PermitRootLogin prohibit-password/PermitRootLogin yes/' /etc/ssh/sshd_config

COPY ./requirements.txt requirements.txt
RUN python3.8 -m pip install -r requirements.txt

RUN echo root:xyxxy | chpasswd

RUN useradd -ms /bin/bash svis
RUN echo svis:xyzzy | chpasswd
RUN adduser svis sudo

EXPOSE 80
EXPOSE 22

COPY start.sh start.sh
ENTRYPOINT sh start.sh
