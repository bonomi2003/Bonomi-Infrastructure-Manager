FROM node:22-alpine AS build
WORKDIR /web
COPY src/Bonomi.BIM.Web/package*.json ./
RUN npm ci
COPY src/Bonomi.BIM.Web/ ./
RUN npm run build

FROM nginx:1.29-alpine
COPY deploy/manager/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /web/dist /usr/share/nginx/html
EXPOSE 80
