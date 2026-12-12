FROM node:22-alpine AS build
WORKDIR /repo/site
COPY site/package.json site/package-lock.json ./
RUN npm ci
# Doc sync resolves links against the repo, including references outside docs/.
COPY . /repo
RUN npm run build

FROM nginx:alpine
COPY site/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /repo/site/dist/ /usr/share/nginx/html/
EXPOSE 80
