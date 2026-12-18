FROM node:26.15.0-alpine AS build
WORKDIR /app
COPY package*.json ./
RUN npm install --global npm@12.2.3 && npm ci
COPY . .
ARG PRUMO_VERSION=dev
ARG PRUMO_EDGE_SHA
ENV PRUMO_VERSION=$PRUMO_VERSION
RUN npm run build

FROM nginx:1.30.9-alpine
COPY --from=build /app/dist /usr/share/nginx/html
COPY nginx.conf /etc/nginx/conf.d/default.conf
EXPOSE 80
