/**  @type {import('tailwindcss').Config} */
module.exports = {
    content: [
        '../Components/**/*.razor',
        '../Components/**/*.razor.css',
        '../../ReTran.App/Components/**/*.razor',
        '../../ReTran.App/Components/**/*.razor.css',

    ],
    safelist: [],
    theme: {
        extend: {},
    },
    plugins: [],
}
